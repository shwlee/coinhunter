import { validateMap, DEFAULT_HURRY_UP_REMOVAL_INTERVAL_MS } from './maps.js';
import {
  DEFAULT_CHARACTER,
  isPlayableCharacter,
  rivalCharacterFor,
} from '../../../shared/characters.js';

export class GameState {
  constructor(map, names, options = {}, random = Math.random) {
    validateMap(map);
    this.mapId = map.id ?? null;
    this.mapRevision = map.revision ?? null;
    this.columns = map.columns;
    this.rows = map.rows;
    this.tiles = [...map.tiles];
    this.settings = {
      ...map.settings,
      hurryUpRemovalIntervalMs: {
        ...DEFAULT_HURRY_UP_REMOVAL_INTERVAL_MS,
        ...map.settings.hurryUpRemovalIntervalMs,
      },
    };
    this.options = { blackMatter: false, destroyWalls: false, ...options };
    this.random = random;
    this.items = [-1, -1, -1, -1];
    this.coinAppearances = {};
    this.effectSequence = 0;
    const starts = [0, this.columns - 1, this.columns * (this.rows - 1), this.tiles.length - 1];
    const startSlot = options.startSlot ?? 0;
    if (!Number.isInteger(startSlot) || startSlot < 0 || startSlot > 3)
      throw new Error('Invalid start slot');
    const duel = ['duel', 'public-duel'].includes(options.mode);
    const duelSlots = [startSlot, 3 - startSlot];
    const slots =
      options.playerStartSlots ||
      (duel
        ? [...duelSlots, ...[0, 1, 2, 3].filter((slot) => !duelSlots.includes(slot))]
        : [startSlot, ...[0, 1, 2, 3].filter((slot) => slot !== startSlot)]);
    if (
      slots.length < names.length ||
      slots
        .slice(0, names.length)
        .some((slot) => !Number.isInteger(slot) || slot < 0 || slot > 3) ||
      new Set(slots.slice(0, names.length)).size !== names.length
    )
      throw new Error('Invalid player start slots');
    this.players = names.map((name, id) => ({
      id,
      name:
        options.mode === 'tournament'
          ? options.playerRoles?.[id] === 'bot' ? `봇 ${id + 1}` : name
          : id === 0
          ? duel
            ? `현재 · ${name}`
            : name
          : duel && id === 1
            ? (options.opponentName ?? `이전 · ${name}`)
            : options.mode === undefined
              ? name
              : `봇 ${id - Number(duel)}`,
      role:
        options.mode === 'tournament'
          ? options.playerRoles[id]
          : id === 0
          ? 'current'
          : duel && id === 1
            ? options.mode === 'public-duel'
              ? 'opponent'
              : 'previous'
            : 'bot',
      characterId:
        options.playerCharacters?.[id] ||
        (id
          ? duel && id === 1
            ? rivalCharacterFor(options.characterId || DEFAULT_CHARACTER)
            : 'kobi'
          : isPlayableCharacter(options.characterId)
            ? options.characterId
            : DEFAULT_CHARACTER),
      startSlot: slots[id],
      position: starts[slots[id]],
      facing: 3,
      score: 0,
      turn: 0,
      effect: null,
      action: null,
      thinking: false,
      lastStatus: 'ready',
      stats: {
        coins: { 10: 0, 30: 0, 100: 0, 200: 0, 500: 0 },
        bonusScore: 0,
        completedTurns: 0,
        moves: 0,
        wallCollisions: 0,
        penalties: 0,
        wallsBroken: 0,
        jumps: 0,
        jumpFailures: 0,
        itemsAcquired: [0, 0, 0, 0],
        itemsUsed: [0, 0, 0, 0],
        algorithmCalls: 0,
        algorithmTotalMs: 0,
        algorithmMaxMs: 0,
        timeouts: 0,
        exceptions: 0,
        invalidResults: 0,
      },
    }));
    this.status = 'ready';
    this.reason = null;
  }

  start(now) {
    if (this.status !== 'ready') throw new Error('Invalid game state');
    this.status = 'playing';
    this.startedAt = now;
    this.nextItemsAt = now + this.settings.itemFirstMs;
    this.nextBlackMatterAt = now + this.settings.blackMatterIntervalMs;
    this.nextWallAt = now + this.settings.destroyWallIntervalMs;
    this.nextRemovalAt = Infinity;
    this.checkFinished();
  }

  isRunning() {
    return this.status === 'playing' || this.status === 'hurryup';
  }

  neighbor(index, direction) {
    const x = index % this.columns;
    const y = Math.floor(index / this.columns);
    if (direction === 0 && x > 0) return index - 1;
    if (direction === 1 && y > 0) return index - this.columns;
    if (direction === 2 && x < this.columns - 1) return index + 1;
    if (direction === 3 && y < this.rows - 1) return index + this.columns;
    return -1;
  }

  eligibleSpaces() {
    const occupied = new Set(this.items.filter((i) => i >= 0));
    for (const player of this.players) {
      // During an action its source cell remains the committed position.
      occupied.add(player.position);
      for (let direction = 0; direction < 4; direction++) {
        let index = player.position;
        for (let distance = 0; distance < 2; distance++) {
          index = this.neighbor(index, direction);
          if (index < 0) break;
          occupied.add(index);
        }
      }
    }
    return this.tiles.flatMap((tile, index) => (tile === 0 && !occupied.has(index) ? [index] : []));
  }

  choose(candidates) {
    return candidates[
      Math.min(candidates.length - 1, Math.floor(this.random() * candidates.length))
    ];
  }

  recordAlgorithmResult(id, result) {
    if (!this.isRunning()) return;
    const stats = this.players[id].stats;
    stats.algorithmCalls++;
    const elapsed = Number.isFinite(result.elapsedMs) ? Math.max(0, result.elapsedMs) : 0;
    stats.algorithmTotalMs += elapsed;
    stats.algorithmMaxMs = Math.max(stats.algorithmMaxMs, elapsed);
    if (result.status === 'timeout') stats.timeouts++;
    if (result.status === 'exception') stats.exceptions++;
    if (result.status === 'invalid-result') stats.invalidResults++;
  }

  beginAction(id, result, now) {
    if (!this.isRunning()) return;
    const player = this.players[id];
    if (player.action) throw new Error('플레이어 액션 중복');
    player.thinking = false;
    player.lastStatus = result.status;
    const effect = player.effect;
    const duration = this.settings.actionMs / (effect?.type === 0 ? 2 : 1);
    const action = {
      type: 'penalty',
      from: player.position,
      to: player.position,
      startedAt: now,
      endsAt: now + duration,
      effectId: effect?.id ?? null,
    };
    if (effect?.type === 3) {
      const spaces = this.eligibleSpaces();
      action.type = spaces.length ? 'jump' : 'jump-failed';
      if (spaces.length) action.to = this.choose(spaces);
      player.lastStatus = 'jump';
    } else if (
      result.status === 'ok' &&
      Number.isInteger(result.value) &&
      result.value >= 0 &&
      result.value <= 3
    ) {
      player.facing = result.value;
      const target = this.neighbor(player.position, result.value);
      action.type = 'confused';
      if (target >= 0) {
        if (this.tiles[target] !== -1) {
          action.type = 'move';
          action.to = target;
        } else if (effect?.type === 1) {
          action.type = 'break';
          action.to = target;
        }
      }
    }
    player.action = action;
    return action;
  }

  completeAction(id, now) {
    const action = this.players[id].action;
    if (!action || now < action.endsAt || !this.isRunning()) return false;
    let completed = false;
    for (const arrivals of this.completeDueActions(now))
      if (arrivals.some(({ player }) => player.id === id)) completed = true;
    return completed;
  }

  *completeDueActions(now) {
    const due = this.players
      .filter((player) => player.action && player.action.endsAt <= now)
      .map((player) => ({ player, action: player.action }))
      .sort((a, b) => a.action.endsAt - b.action.endsAt);

    for (let first = 0; first < due.length && this.isRunning();) {
      const arrivalTime = due[first].action.endsAt;
      const coinsAtArrival = new Map();
      let end = first;
      while (end < due.length && due[end].action.endsAt === arrivalTime) {
        const { player, action } = due[end++];
        this.#settleAction(player, action, now, coinsAtArrival);
      }
      // The last coin ends the match once every arrival at this instant settles.
      this.checkFinished();
      yield due.slice(first, end);
      first = end;
    }
  }

  #settleAction(player, action, now, coinsAtArrival) {
    const effect = player.effect?.id === action.effectId ? player.effect : null;
    const stats = player.stats;
    stats.completedTurns++;
    if (action.type === 'confused') stats.wallCollisions++;
    if (action.type === 'penalty') stats.penalties++;
    if (action.type === 'jump-failed') stats.jumpFailures++;
    if (effect?.type === 0 || effect?.type === 3) stats.itemsUsed[effect.type]++;
    if (action.type === 'break' && this.tiles[action.to] === -1) {
      this.tiles[action.to] = 0;
      stats.wallsBroken++;
      if (effect?.type === 1) stats.itemsUsed[1]++;
      if (effect?.type === 1) effect.remaining--;
    } else if (action.type === 'move' || action.type === 'jump') {
      if (this.tiles[action.to] !== -1) {
        player.position = action.to;
        if (action.type === 'move') stats.moves++;
        else stats.jumps++;
        const sharedCoin = coinsAtArrival.get(action.to);
        const coin = sharedCoin ?? this.tiles[action.to];
        if (coin > 0) {
          if (sharedCoin === undefined) {
            coinsAtArrival.set(action.to, coin);
            this.tiles[action.to] = 0;
            delete this.coinAppearances[action.to];
          }
          player.score += coin * (effect?.type === 2 ? 2 : 1);
          stats.coins[coin]++;
          if (effect?.type === 2) {
            stats.bonusScore += coin;
            stats.itemsUsed[2]++;
          }
          if (effect?.type === 2) effect.remaining--;
          player.coinBurstAt = now;
          player.coinBurstValue = coin;
          player.coinBurstPosition = action.to;
          player.coinBurstBoosted = effect?.type === 2;
        }
        const item = this.items.indexOf(action.to);
        if (item >= 0) {
          this.items[item] = -1;
          stats.itemsAcquired[item]++;
          player.effect = {
            type: item,
            remaining: this.settings.itemDuration,
            id: ++this.effectSequence,
          };
        }
      }
    }
    if (effect && (effect.type === 0 || effect.type === 3)) effect.remaining--;
    if (player.effect?.id === effect?.id && effect?.remaining <= 0) player.effect = null;
    player.action = null;
  }

  update(now) {
    if (!this.isRunning()) return;
    if (this.status === 'playing' && now - this.startedAt >= this.settings.runningTimeMs) {
      this.status = 'hurryup';
      this.nextRemovalAt = now;
    }
    if (now >= this.nextItemsAt) {
      this.nextItemsAt = now + this.settings.itemIntervalMs;
      if (this.items.every((index) => index === -1)) {
        const spaces = this.eligibleSpaces();
        if (spaces.length >= 4) {
          this.items = Array.from({ length: 4 }, () => {
            const chosen = this.choose(spaces);
            spaces.splice(spaces.indexOf(chosen), 1);
            return chosen;
          });
        }
      }
    }
    if (this.options.blackMatter && this.status === 'playing' && now >= this.nextBlackMatterAt) {
      this.nextBlackMatterAt = now + this.settings.blackMatterIntervalMs;
      const spaces = this.eligibleSpaces();
      for (let i = 0; i < 4 && spaces.length; i++) {
        const chosen = this.choose(spaces);
        spaces.splice(spaces.indexOf(chosen), 1);
        this.tiles[chosen] = 500;
        this.coinAppearances[chosen] = now;
      }
    }
    if (this.options.destroyWalls && now >= this.nextWallAt) {
      this.nextWallAt = now + this.settings.destroyWallIntervalMs;
      const walls = this.tiles.flatMap((value, index) => (value === -1 ? [index] : []));
      if (walls.length) this.tiles[this.choose(walls)] = 0;
    }
    if (this.status === 'hurryup' && now >= this.nextRemovalAt) {
      const values = this.tiles.filter((value) => value > 0);
      if (values.length) {
        const cheapest = Math.min(...values);
        const coins = this.tiles.flatMap((value, index) => (value === cheapest ? [index] : []));
        this.tiles[this.choose(coins)] = 0;
        this.nextRemovalAt = now + this.settings.hurryUpRemovalIntervalMs[cheapest];
      }
      this.checkFinished();
    }
  }

  checkFinished() {
    if (!this.tiles.some((value) => value > 0)) this.finish('coins-collected');
  }
  finish(reason) {
    if (this.status === 'finished') return;
    this.status = 'finished';
    this.reason = reason;
    for (const player of this.players) {
      player.thinking = false;
      player.action = null;
    }
  }
  snapshot(now) {
    return structuredClone({
      mapId: this.mapId,
      mapRevision: this.mapRevision,
      columns: this.columns,
      rows: this.rows,
      tiles: this.tiles,
      items: this.items,
      coinAppearances: this.coinAppearances,
      players: this.players,
      status: this.status,
      reason: this.reason,
      serverTime: now,
      remainingMs: Math.max(0, this.settings.runningTimeMs - (now - this.startedAt)),
    });
  }
}
