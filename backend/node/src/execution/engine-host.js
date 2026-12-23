import { randomUUID, createHash } from 'node:crypto';
import { readFile, open, rename } from 'node:fs/promises';
import { join } from 'node:path';
import { once } from 'node:events';
import { availableParallelism, totalmem, hostname } from 'node:os';
import { createRequire } from 'node:module';
import { Match } from '../game/match.js';
import { EngineFrameDecoder, encodeEngineFrame } from './engine-protocol.js';
import { EventCollector, FileJournalStorage } from './jsonl-collector.js';
import { CandidateArtifacts } from '../runtime/csharp-artifacts.js';
import { createCSharpCandidateRegistry } from '../runtime/runner-registry.js';

const enginePackageVersion = createRequire(import.meta.url)('../../../package.json').version;

// The frozen seed reproduces the random sequence; player timing may still
// change the order in which independent actions consume that sequence.
function seededRandom(seed) {
  let state = seed >>> 0;
  return () => {
    state = (state + 0x6d2b79f5) | 0;
    let value = Math.imul(state ^ (state >>> 15), 1 | state);
    value ^= value + Math.imul(value ^ (value >>> 7), 61 | value);
    return ((value ^ (value >>> 14)) >>> 0) / 4294967296;
  };
}

let match,
  matchId,
  collector,
  privateCollector,
  closed = false,
  sending = false,
  latest,
  latestRecording;
const commands = [];
async function send(type, payload, correlationId) {
  const message = {
    contractVersion: 1,
    matchId,
    messageId: randomUUID(),
    type,
    payload,
    ...(correlationId ? { correlationId } : {}),
  };
  if (type === 'snapshot') latest = message;
  else if (type === 'recording-status') latestRecording = message;
  else {
    if (commands.length >= 32) throw new Error('control-overflow');
    commands.push(message);
  }
  if (sending) return;
  sending = true;
  try {
    while (commands.length || latest || latestRecording) {
      const next = commands.shift() || latestRecording || latest;
      if (next === latest) latest = null;
      if (next === latestRecording) latestRecording = null;
      if (!process.stdout.write(encodeEngineFrame(next))) await once(process.stdout, 'drain');
    }
  } finally {
    sending = false;
  }
}
async function writeReceipt(directory, payload) {
  const path = join(directory, matchId + '.result.json');
  const file = await open(path + '.tmp', 'wx');
  try {
    await file.writeFile(JSON.stringify({ contractVersion: 1, matchId, payload }));
    await file.sync();
  } finally {
    await file.close();
  }
  await rename(path + '.tmp', path);
}
async function finish(reason = 'manager-disconnected') {
  if (closed) {
    // A stop/disconnect arriving during a natural finish must still interrupt
    // the pending timing drain; the original finish owns receipt publication.
    if (match && reason !== 'coins-collected') await match.stop(reason).catch(() => {});
    return;
  }
  closed = true;
  if (match) await match.stop(reason);
  const recording = collector
    ? await collector.finish()
    : { status: 'failed', durableThroughSeq: 0 };
  recording.key = matchId;
  const finalReason = match?.state?.reason || reason;
  const outcome =
    finalReason === 'coins-collected'
      ? 'finished'
      : [
            'user-stopped',
            'account-ended',
            'server-shutdown',
            'prepare-expired',
            'tournament-priority',
          ].includes(finalReason)
        ? 'aborted'
        : 'failed';
  const payload = {
    contractVersion: 1,
    matchId,
    resultVersion: 1,
    outcome,
    reason: finalReason,
    officialTiming: match?.officialTiming ?? [],
    scores: (match?.state?.players || []).map((player) => ({
      playerId: player.id,
      score: player.score,
    })),
    snapshot: match?.latest || null,
    recording,
  };
  if (privateCollector) {
    const privateRecording = await privateCollector.finish();
    privateRecording.key = matchId;
    try {
      await writeReceipt(process.env.COINHUNTER_ENGINE_PRIVATE_LOGS, {
        ...payload,
        officialTiming: match?.privateOfficialTiming ?? [],
        recording: privateRecording,
      });
    } catch {
      // The manager can recover the durable prefix, but cannot certify a missing receipt.
    }
  }
  if (matchId && collector) {
    try {
      await writeReceipt(process.env.COINHUNTER_ENGINE_LOGS, payload);
    } catch {
      payload.recording = { ...recording, receiptStatus: 'failed' };
    }
  }
  if (matchId && !process.stdout.destroyed) await send('closed', payload);
  process.stdin.destroy();
}
async function handle(message) {
  if (matchId && message.matchId !== matchId) throw new Error('match-mismatch');
  matchId = message.matchId;
  if (message.type === 'initialize') {
    if (match) throw new Error('already-initialized');
    const request = message.payload;
    if (request.matchId !== matchId || request.contractVersion !== 1)
      throw new Error('invalid-request');
    const sources = [];
    let dependencies;
    let candidates;
    if (process.env.COINHUNTER_CSHARP_CANDIDATE_SNAPSHOT) {
      const bytes = await readFile(process.env.COINHUNTER_CSHARP_CANDIDATE_SNAPSHOT);
      if (bytes.length > 65536) throw new Error('candidate-snapshot-limit');
      candidates = JSON.parse(bytes.toString('utf8'));
      if (
        candidates.gameId !== matchId ||
        request.scope.kind !== 'user' ||
        !Array.isArray(candidates.players)
      )
        throw new Error('candidate-binding');
      const artifacts = new CandidateArtifacts();
      dependencies = {
        artifacts,
        registry: createCSharpCandidateRegistry({
          javascript: { resolveArtifact: artifacts.javascript.resolve },
          csharp: { resolveArtifact: artifacts.resolveCSharp },
        }),
      };
    }
    for (const participant of request.participants) {
      if (participant.language === 'csharp' && candidates) {
        const found = candidates.players.filter(
          (p) => p.playerId === participant.playerId && p.runId === participant.runId,
        );
        if (found.length !== 1 || found[0].gameId !== matchId)
          throw new Error('candidate-player-binding');
        sources.push({ csharp: found[0] });
        continue;
      }
      if (participant.language !== 'javascript') throw new Error('unsupported-language');
      const source = participant.source;
      if (!/^[a-f0-9-]{36}$/.test(source.sourceKey)) throw new Error('invalid-source');
      const path = join(process.env.COINHUNTER_ENGINE_SOURCES, source.sourceKey + '.js');
      const bytes = await readFile(path);
      if (
        bytes.length !== source.byteLength ||
        createHash('sha256').update(bytes).digest('hex') !== source.sha256
      )
        throw new Error('source-integrity');
      sources.push({ path });
    }
    collector = new EventCollector(
      new FileJournalStorage(process.env.COINHUNTER_ENGINE_LOGS, matchId),
      {
        onFailure: () => {
          void finish('recording-failure');
        },
      },
    );
    await collector.initialize();
    if (process.env.COINHUNTER_ENGINE_PRIVATE_LOGS) {
      privateCollector = new EventCollector(
        new FileJournalStorage(process.env.COINHUNTER_ENGINE_PRIVATE_LOGS, matchId),
        {
          onFailure: () => { void finish('recording-failure'); },
          onDurable: (durableThroughSeq) => {
            void send('recording-status', { stream: 'private', durableThroughSeq })
              .catch(() => finish('transport-failure'));
          },
        },
      );
      await privateCollector.initialize();
      privateCollector.record('execution-created', {
        matchId,
        requestId: request.requestId,
        participants: request.participants,
        map: request.map,
        ...(request.tournament && { tournament: request.tournament, randomSeed: String(request.tournament.seed) }),
        environment: {
          engineVersion: process.env.COINHUNTER_ENGINE_VERSION || enginePackageVersion,
          nodeVersion: process.version,
          operatingSystem: process.platform,
          architecture: process.arch,
          logicalProcessors: availableParallelism(),
          memoryBytes: totalmem(),
          hostIdentity: hostname(),
        },
      });
    }
    collector.record('execution-created', {
      matchId,
      requestId: request.requestId,
      participants:
        request.options.mode === 'public-duel'
          ? request.participants.map(({ playerId, language, startSlot, characterId }) => ({
              playerId,
              language,
              startSlot,
              characterId,
            }))
          : request.participants,
      map: request.map,
    });
    match = new Match(
      request.map,
      sources,
      {
        ...request.options,
        gameId: matchId,
        participants: request.participants,
        startSlot: request.participants[0].startSlot,
        characterId: request.participants[0].characterId,
        playerStartSlots: request.participants.map((player) => player.startSlot),
        playerCharacters: request.participants.map((player) => player.characterId),
        ...(request.tournament && { playerRoles: request.participants.map((player) => player.tournament.botId ? 'bot' : 'entrant') }),
        record: (type, payload) => collector.record(type, payload),
        privateRecord: privateCollector && ((type, payload) => privateCollector.record(type, payload)),
      },
      request.tournament ? { ...dependencies, random: seededRandom(request.tournament.seed) } : dependencies,
    );
    match.on('snapshot', (snapshot) => {
      void send('snapshot', snapshot).catch(() => finish('transport-failure'));
    });
    match.once('closed', () => {
      void finish(match.state?.reason);
    });
    match.once('cleanup-failed', () => {
      closed = true;
      // No complete receipt: the parent must drain every group and recover the
      // durable journal prefix. A broken runner channel is not a clean close.
      void send('failed', {
        code: 'runner-cleanup-failed',
        stage: 'execution',
        message: 'Runner cleanup failed.',
      })
        .catch(() => {})
        .finally(() => process.stdin.destroy());
    });
    await match.prepare();
    await send(
      'prepared',
      {
        standings: match.preparedPlayers,
        players: match.runners.map((runner, i) => ({
          playerId: i,
          runId: request.participants[i].runId,
          name: match.preparedPlayers[i].name,
        })),
      },
      message.messageId,
    );
  } else if (message.type === 'start') {
    if (!match?.prepared) throw new Error('not-prepared');
    if (!match.running) match.run();
    await send('ack', { state: 'running' }, message.messageId);
  } else if (message.type === 'stop') await finish(message.payload.reason || 'user-stopped');
  else throw new Error('unexpected-command');
}
const decoder = new EngineFrameDecoder();
let chain = Promise.resolve();
process.stdin.on('data', (chunk) => {
  try {
    for (const message of decoder.push(chunk)) chain = chain.then(() => handle(message));
    chain = chain.catch(async () => {
      if (matchId)
        await send('failed', {
          code: 'engine-failure',
          stage: 'execution',
          message: 'Game engine failed.',
        }).catch(() => {});
      await finish('runtime-failure');
    });
  } catch {
    void finish('protocol-failure');
  }
});
process.stdin.on('end', () => {
  void chain.finally(() => finish());
});
process.stdout.on('error', () => {
  void finish('manager-disconnected');
});
for (const signal of ['SIGINT', 'SIGTERM'])
  process.on(signal, () => {
    void finish('server-shutdown');
  });
