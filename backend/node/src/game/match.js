import { EventEmitter } from 'node:events';
import { randomUUID } from 'node:crypto';
import { setTimeout as delay } from 'node:timers/promises';
import { JavaScriptArtifacts } from '../runtime/javascript-artifacts.js';
import { createJavaScriptRegistry } from '../runtime/runner-registry.js';
import { ALGORITHM_MEMORY_LIMIT_BYTES } from '../runtime/policy.js';
import {
  RunnerFault,
  assertOfficialCall,
  assertRunnerInfo,
  assertMoveResult,
} from '../runtime/contracts/validation.js';
import { GameState } from './state.js';
import { MatchOutput } from './match-output.js';
import { systemMatchClock, MATCH_TICK_MS } from './match-clock.js';

// Give already dispatched calls their normal 500ms budget plus transport grace.
// This is a finalization deadline, independent of each algorithm's turn budget.
const FINAL_CALL_DRAIN_MS = 1000;

export class Match extends EventEmitter {
  constructor(map, sources, options = {}, dependencies = {}) {
    super();
    if (sources.length < 1 || sources.length > 4) throw new Error('플레이어는 1~4명이어야 합니다.');
    this.map = structuredClone(map);
    this.sources = [...sources];
    const { gameId, participants, runnerFactory, record, privateRecord, ...gameOptions } = options;
    this.options = structuredClone(gameOptions);
    this.participants = participants ? structuredClone(participants) : undefined;
    this.runners = [];
    this.contexts = [];
    this.initializationFailures = new Map();
    this.callIds = sources.map(() => 0);
    this.callTotals = sources.map(() => ({
      invoked: 0,
      measured: 0,
      unknown: 0,
      measuredNs: 0,
      settled: 0,
    }));
    this.turns = new Map();
    this.actionReady = new Map();
    this.phase = 'created';
    this.gameId = gameId ?? randomUUID();
    this.clock = dependencies.clock || systemMatchClock;
    this.random = dependencies.random || Math.random;
    this.artifacts = dependencies.artifacts || new JavaScriptArtifacts();
    this.registry =
      dependencies.registry ||
      createJavaScriptRegistry({ resolveArtifact: this.artifacts.resolve });
    this.runnerFactory =
      dependencies.runnerFactory || runnerFactory || ((context) => this.registry.create(context));
    this.output = new MatchOutput(dependencies.record || record, () =>
      this.stopDetached('recording-failure'),
    );
    this.privateOutput = privateRecord && new MatchOutput(privateRecord, () =>
      this.stopDetached('recording-failure'),
    );
  }
  get logs() {
    return this.output.logs;
  }
  countOfficialCall(id, timing) {
    const totals = this.callTotals[id];
    totals.settled++;
    if (!timing) totals.unknown++;
    else if (timing.invoked) {
      totals.invoked++;
      if (timing.elapsedNs !== null) {
        const sum = totals.measuredNs + timing.elapsedNs;
        if (!Number.isSafeInteger(sum)) {
          // The complete total is unavailable. Keep the previous exact partial
          // sum, and stop accepting time observations for official judgement.
          throw new RunnerFault('protocol-error', 'move');
        }
        totals.measured++;
        totals.measuredNs = sum;
      }
    }
  }

  get officialTiming() {
    return this.privateOfficialTiming.filter(t => this.options.mode !== 'public-duel' || t.playerId !== 1);
  }
  get privateOfficialTiming() {
    return this.callTotals.flatMap((counts, playerId) => {
      if (!this.contexts[playerId]) return [];
      const { settled, ...measured } = counts;
      measured.unknown += this.callIds[playerId] - settled;
      const totalNs =
        measured.unknown === 0 && measured.invoked === measured.measured
          ? measured.measuredNs
          : null;
      return [{ playerId, runId: this.contexts[playerId].runId, ...measured, totalNs }];
    });
  }
  get latest() {
    return this.output.latest;
  }
  get preparedPlayers() {
    return this.state.players.map(({ id, name, role, startSlot, characterId, score, turn }) => ({
      id,
      name,
      role,
      startSlot,
      characterId,
      score,
      turn,
    }));
  }
  record(type, payload) {
    this.privateOutput?.record(type, {
      ...payload,
      ...(payload.officialTiming && { officialTiming: this.privateOfficialTiming }),
      ...(type === 'prepared' && { artifacts: this.contexts.map(({playerId, artifact}) => ({playerId, artifact})) }),
    });
    if (this.options.mode === 'public-duel') {
      // The requester's downloadable journal contains game events and their own diagnostics.
      if (type === 'prepared') {
        const { players, map, options } = payload;
        return this.output.record(type, { players, map, options });
      }
      if (payload.player === 1) {
        if (type === 'algorithm-result') {
          const { player, turn, result } = payload;
          return this.output.record(type, {
            player,
            turn,
            result: { direction: result.direction, status: result.status },
          });
        }
        if (!['turn-requested', 'action-started', 'action-completed'].includes(type)) return true;
      }
    }
    return this.output.record(type, payload);
  }

  start() {
    if (this.stopping) return Promise.reject(new RunnerFault('cancelled', 'initialize'));
    if (!this.starting)
      this.starting = (async () => {
        await this.prepare();
        if (this.stopping) throw new RunnerFault('cancelled', 'initialize');
        this.run();
      })();
    return this.starting;
  }
  prepare() {
    if (this.stopping) return Promise.reject(new RunnerFault('cancelled', 'initialize'));
    if (!this.preparing) {
      this.phase = 'preparing';
      // Reserve single-flight before calling injectable preparation code.
      this.preparing = Promise.resolve().then(() => this.prepareRunners());
    }
    return this.preparing;
  }
  async closeRunners() {
    const results = await Promise.allSettled(this.runners.map(async (runner) => runner.close()));
    if (results.some((result) => result.status === 'rejected'))
      throw new RunnerFault('unresponsive', 'close');
  }
  async prepareRunners() {
    try {
      for (let index = 0; index < this.sources.length; index++) {
        if (this.stopping) throw new RunnerFault('cancelled', 'initialize');
        const participant = this.participants?.[index];
        const language = participant?.language ?? 'javascript';
        if (!this.registry.supportedLanguages.includes(language))
          throw new RunnerFault('unavailable', 'initialize');
        const artifact = await this.artifacts.register(
          this.sources[index],
          participant?.source,
          language,
        );
        if (this.stopping) throw new RunnerFault('cancelled', 'initialize');
        const context = {
          contractVersion: 1,
          gameId: this.gameId,
          playerId: index,
          runId: participant?.runId ?? randomUUID(),
          language,
          artifact,
          limits: {
            turnMs: 500,
            algorithmMemoryBytes: language === 'javascript' ? ALGORITHM_MEMORY_LIMIT_BYTES : null,
          },
        };
        this.contexts.push(context);
        const runner = this.runnerFactory(context);
        this.runners.push(runner);
        runner.on?.('transition', (transition) => {
          if (this.stopping) return;
          this.record('runner-lifecycle', { player: index, ...transition });
          if (this.state) {
            this.state.players[index].executionState = transition.state;
            this.state.players[index].executionReason =
              index === 1 && this.options.mode === 'public-duel'
                ? null
                : (transition.reason ?? null);
          }
          if (transition.state === 'failed') this.stopDetached('runner-cleanup-unconfirmed');
          else if (this.state) this.publish();
        });
      }
      if (this.stopping) throw new RunnerFault('cancelled', 'initialize');
      const initialized = await Promise.allSettled(
        this.runners.map(async (runner, index) =>
          runner.initialize({
            playerNumber: index,
            columns: this.map.columns,
            rows: this.map.rows,
          }),
        ),
      );
      if (this.stopping) throw new RunnerFault('cancelled', 'initialize');
      const infos = [];
      for (const [index, result] of initialized.entries()) {
        if (result.status === 'fulfilled') {
          infos.push(assertRunnerInfo(result.value, this.contexts[index]));
          continue;
        }
        const reason = result.reason;
        if (this.options.mode !== 'tournament' ||
            this.participants?.[index]?.tournament?.submissionId == null ||
            !(reason instanceof RunnerFault) || !reason.initializationFailure)
          throw reason;
        // A failed guest is disabled only after its own lifetime owner has
        // confirmed cleanup. Unconfirmed cleanup remains a game-level fault.
        await this.runners[index].close();
        this.initializationFailures.set(index, reason.initializationFailure);
        infos.push(null);
      }
      this.state = new GameState(
        this.map,
        infos.map((info) => info?.name ?? '알고리즘 초기화 실패'),
        this.options,
        this.random,
      );
      for (const [id, reason] of this.initializationFailures) {
        this.state.players[id].executionState = 'disabled';
        this.state.players[id].executionReason = reason;
      }
      this.prepared = true;
      this.phase = 'ready';
      this.record('prepared', {
        runners: infos.filter(Boolean),
        ...(this.initializationFailures.size > 0 && {
          initializationFailures: [...this.initializationFailures].map(([playerId, reason]) => ({ playerId, reason })),
        }),
        players: this.state.players,
        map: this.map,
        options: {
          mode: this.options.mode,
          blackMatter: this.options.blackMatter,
          destroyWalls: this.options.destroyWalls,
        },
      });
      if (this.stopping) throw new RunnerFault('cancelled', 'initialize');
    } catch (error) {
      this.prepared = false;
      if (!this.stopping) this.phase = 'failed';
      try {
        await this.closeRunners();
      } finally {
        this.artifacts.clear();
      }
      throw error;
    }
  }

  run() {
    if (this.phase !== 'ready' || !this.prepared || this.stopping)
      throw new Error('Invalid match state');
    this.running = true;
    this.phase = 'running';
    this.state.start(this.clock.now());
    this.record('started', { game: this.state.snapshot(this.clock.now()) });
    if (this.stopping) return;
    this.timer = this.clock.setInterval(() => this.tick(), MATCH_TICK_MS);
    this.publish();
    this.tick();
  }
  tick() {
    if (this.phase !== 'running' || this.stopping || !this.state) return;
    try {
      this.advance();
    } catch {
      this.stopDetached('runtime-failure');
    }
  }
  advance() {
    const now = this.clock.now();
    for (const arrivals of this.state.completeDueActions(now)) {
      const game = this.state.snapshot(now);
      for (const { player, action } of arrivals) {
        this.actionReady.set(player.id, { dueAt: action.endsAt, detectedAt: now });
        this.record('action-completed', {
          player: player.id,
          turn: player.turn,
          action,
          game,
          timing: {
            completedAt: now,
            completionDetectionDelayMs: Math.max(0, now - action.endsAt),
          },
        });
        if (this.stopping) return;
      }
    }
    const before = JSON.stringify([this.state.tiles, this.state.items, this.state.status]);
    this.state.update(now);
    if (before !== JSON.stringify([this.state.tiles, this.state.items, this.state.status]))
      this.record('world-updated', { game: this.state.snapshot(now) });
    if (this.stopping) return;
    if (!this.state.isRunning()) {
      this.stopDetached(this.state.reason);
      return;
    }
    if (
      this.options.mode !== 'tournament' && this.runners.every((r) => r.state === 'disabled') &&
      this.state.players.every((p) => !p.action && !p.thinking) &&
      this.turns.size === 0
    ) {
      this.stopDetached('all-players-disabled');
      return;
    }
    for (const player of this.state.players) {
      if (this.stopping) break;
      if (!player.action && !player.thinking) this.requestTurn(player.id);
    }
    this.publish();
  }

  requestTurn(id) {
    const player = this.state?.players[id];
    if (
      this.phase !== 'running' ||
      this.stopping ||
      !this.state.isRunning() ||
      !player ||
      player.action ||
      player.thinking ||
      this.initializationFailures.has(id) ||
      ['resetting', 'disabled', 'closed', 'closing'].includes(this.runners[id]?.state) ||
      this.turns.has(id)
    )
      return Promise.resolve(false);
    const turn = ++player.turn;
    player.thinking = true;
    let settle;
    const pending = new Promise((resolve) => {
      settle = resolve;
    });
    this.turns.set(id, pending);
    // Reserve busy state before any callback can reenter the engine.
    const done = () => {
      this.turns.delete(id);
      settle(true);
    };
    void this.performTurn(id, turn).then(done, () => {
      this.stopDetached('runtime-failure');
      done();
    });
    return pending;
  }
  async performTurn(id, turn) {
    const player = this.state.players[id];
    const requestedAt = this.clock.now();
    const ready = this.actionReady.get(id);
    this.actionReady.delete(id);
    this.record('turn-requested', {
      player: id,
      turn,
      position: player.position,
      jump: player.effect?.type === 3,
      scheduling: ready
        ? {
            actionEndedAt: ready.dueAt,
            completionDetectedAt: ready.detectedAt,
            requestedAt,
            completionDetectionDelayMs: Math.max(0, ready.detectedAt - ready.dueAt),
            completionToRequestMs: Math.max(0, requestedAt - ready.detectedAt),
            actionToRequestMs: Math.max(0, requestedAt - ready.dueAt),
          }
        : null,
    });
    if (this.stopping) return;
    if (player.effect?.type === 3) {
      this.state.beginAction(id, { status: 'ok', value: 0 }, this.clock.now());
      this.record('action-started', {
        player: id,
        turn,
        action: player.action,
        facing: player.facing,
      });
      if (!this.stopping) this.publish();
      return;
    }
    const context = this.contexts[id];
    const callId = ++this.callIds[id];
    let result;
    const dispatchInfo = this.runners[id].info;
    try {
      const request = {
        contractVersion: 1,
        gameId: context.gameId,
        playerId: id,
        runId: context.runId,
        callId,
        map: [...this.state.tiles],
        myPosition: player.position,
        items: [...this.state.items],
      };
      const dispatchStartedAt = this.clock.now();
      const response = this.runners[id].move(request);
      this.record('algorithm-dispatched', {
        player: id,
        turn,
        callId,
        dispatchStartedAt,
        scheduling: ready
          ? {
              actionEndedAt: ready.dueAt,
              completionDetectedAt: ready.detectedAt,
              dispatchStartedAt,
              completionDetectionDelayMs: Math.max(0, ready.detectedAt - ready.dueAt),
              completionToDispatchMs: Math.max(0, dispatchStartedAt - ready.detectedAt),
              acceptanceToDispatchMs: Math.max(0, dispatchStartedAt - requestedAt),
              actionToDispatchMs: Math.max(0, dispatchStartedAt - ready.dueAt),
            }
          : null,
      });
      result = await response;
      assertMoveResult(result, dispatchInfo, callId);
    } catch (error) {
      let officialCall = error?.officialCall ?? error?.playerRecovery?.officialCall ?? null;
      const officialExecutionMs =
        error?.officialExecutionMs ?? error?.playerRecovery?.officialExecutionMs;
      if (officialCall !== null) {
        try {
          if (!Number.isFinite(officialExecutionMs)) throw new Error('Missing execution bound');
          assertOfficialCall(officialCall, officialExecutionMs);
        } catch {
          officialCall = null;
        }
      }
      this.countOfficialCall(id, officialCall);
      if (
        !this.stopping &&
        error instanceof RunnerFault &&
        error.playerRecovery &&
        ['resetting', 'disabled', 'ready'].includes(this.runners[id].state)
      ) {
        player.thinking = false;
        player.lastStatus = error.playerRecovery.state;
        this.record('algorithm-unavailable', {
          player: id,
          turn,
          callId,
          runId: context.runId,
          instanceId: dispatchInfo.instanceId,
          ...error.playerRecovery,
          officialCall,
          officialExecutionMs: officialCall ? officialExecutionMs : null,
        });
        this.publish();
        return;
      }
      this.record(this.stopping ? 'late-failure' : 'runtime-failure', {
        player: id,
        turn,
        callId,
        code: error instanceof RunnerFault ? error.code : 'protocol-error',
        runId: context.runId,
        instanceId: dispatchInfo.instanceId,
        officialCall,
        officialExecutionMs: officialCall ? officialExecutionMs : null,
        ...(this.stopping &&
          this.stopReason === 'coins-collected' && { officialTiming: this.officialTiming }),
        ...(['exception', 'operation-limit', 'cancelled'].includes(error?.userStatus)
          ? { status: error.userStatus }
          : {}),
        ...(error instanceof RunnerFault && error.diagnostic
          ? { diagnostic: error.diagnostic }
          : {}),
        ...(error instanceof RunnerFault && error.infrastructureFailure
          ? { infrastructureFailure: error.infrastructureFailure, gcEntry: error.gcEntry }
          : {}),
      });
      // Never await stop from a job that stop itself must drain.
      if (!this.stopping)
        this.stopDetached(
          error instanceof RunnerFault && error.infrastructureFailure
            ? error.infrastructureFailure
            : 'runtime-failure',
        );
      return;
    }
    this.countOfficialCall(id, result.timings.officialCall);
    if (this.stopping || !this.state.isRunning()) {
      this.record('late-result', {
        player: id,
        turn,
        result,
        ...(this.stopReason === 'coins-collected' && { officialTiming: this.officialTiming }),
      });
      return;
    }
    this.record('algorithm-result', { player: id, turn, result });
    if (this.runners[id].lastObservation)
      this.record('runtime-observation', {
        player: id,
        turn,
        callId,
        instanceId: result.instanceId,
        policy: this.runners[id].observationPolicy,
        memory: this.runners[id].lastObservation,
      });
    if (this.stopping) return;
    const actionResult = {
      status: result.status,
      value: result.direction,
      elapsedMs: result.timings.executionMs,
    };
    this.state.recordAlgorithmResult(id, actionResult);
    if (id !== 1 || this.options.mode !== 'public-duel') this.output.appendDebug(id, turn, result);
    this.state.beginAction(id, actionResult, this.clock.now());
    this.record('action-started', {
      player: id,
      turn,
      action: player.action,
      facing: player.facing,
    });
    if (!this.stopping) this.publish();
  }

  publish() {
    if (!this.state || this.output.sealed) return;
    const latest = this.output.snapshot(this.state, this.clock.now());
    try {
      this.emit('snapshot', latest);
    } catch {
      this.stopDetached('transport-failure');
    }
  }
  stopDetached(reason) {
    // Timer/event callbacks must not create unhandled rejections. Explicit callers still
    // receive the original rejected close promise and can report resource-release failure.
    void this.stop(reason).catch(() => {});
  }
  stop(reason = 'user-stopped') {
    if (this.closed) {
      if (reason !== 'coins-collected') this.drainController?.abort();
      return this.closed;
    }
    this.stopping = true;
    this.running = false;
    this.phase = 'stopping';
    this.stopReason = this.state?.reason || reason;
    if (reason === 'coins-collected' && !this.output.failure)
      this.drainController = new AbortController();
    // Reserve settlement before synchronous output/listener callbacks can reenter stop.
    let resolve, reject;
    this.closed = new Promise((onResolve, onReject) => {
      resolve = onResolve;
      reject = onReject;
    });
    this.clock.clearInterval(this.timer);
    this.state?.finish(this.stopReason);
    this.record('finished', {
      reason: this.stopReason,
      game: this.state?.snapshot(this.clock.now()) || null,
      officialTiming: this.officialTiming,
    });
    this.publish();
    void this.shutdown().then(resolve, (error) => {
      reject(error);
      // An embedding engine needs a terminal fault even if a runner cannot
      // confirm clean closure. Explicit stop callers still receive the error.
      for (const listener of this.rawListeners('cleanup-failed')) {
        try {
          listener.call(this, error);
        } catch {
          /* Parent supervision remains authoritative. */
        }
      }
    });
    return this.closed;
  }
  async shutdown() {
    let failure;
    try {
      if (this.drainController) {
        const { signal } = this.drainController;
        try {
          await Promise.race([
            Promise.allSettled([...this.turns.values()]),
            delay(FINAL_CALL_DRAIN_MS, undefined, { signal }).catch((error) => {
              if (error.name !== 'AbortError') throw error;
            }),
          ]);
        } finally {
          this.drainController.abort();
        }
      }
      // Start closing now, including an initializing/computing runner. Later creation is
      // prohibited by stopping; preparation will also settle its own failure/cleanup.
      const closing = this.closeRunners();
      // Attach immediately, so even an early close rejection is observed.
      const cleanup = await Promise.allSettled([closing, this.preparing]);
      if (cleanup[0].status === 'rejected') failure = cleanup[0].reason;
      // Also include a factory that reentered stop immediately before returning its runner.
      try {
        await this.closeRunners();
      } catch (error) {
        failure ||= error;
      }
      if (failure) throw failure;
      // No collector may finish until all late-result/error producers have stopped.
      await Promise.allSettled([...this.turns.values()]);
      this.artifacts.clear();
      this.actionReady.clear();
    } catch (error) {
      failure = error;
    }
    if (failure) {
      this.phase = 'failed';
      throw failure;
    }
    this.output.seal();
    this.privateOutput?.seal();
    this.phase = 'closed';
    // 'closed' means resources + engine continuations drained, not just game over.
    for (const listener of this.rawListeners('closed')) {
      try {
        listener.call(this);
      } catch {
        /* One observer cannot suppress other close notifications. */
      }
    }
  }
}
