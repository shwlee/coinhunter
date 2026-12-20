import test from 'node:test';
import assert from 'node:assert/strict';
import net from 'node:net';
import { randomUUID, randomBytes } from 'node:crypto';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { CSharpResetRunner } from '../../backend/node/src/runtime/csharp-reset-runner.js';
import { RunnerFault } from '../../backend/node/src/runtime/contracts/validation.js';

const secret = () => randomBytes(32).toString('hex');
const endpoint = () =>
  process.platform === 'win32'
    ? `\\\\.\\pipe\\coinhunter-reset-test-${randomUUID()}`
    : join(tmpdir(), `coinhunter-reset-test-${randomUUID()}`);
async function fixture(options = {}) {
  const sockets = new Set(),
    servers = [],
    commands = [],
    transitions = [];
  const context = {
    contractVersion: 1,
    gameId: randomUUID(),
    playerId: 0,
    runId: randomUUID(),
    language: 'csharp',
    limits: { turnMs: 500, algorithmMemoryBytes: null },
  };
  const artifact = {
    contractVersion: 1,
    artifactId: randomUUID(),
    language: 'csharp',
    source: { sourceKey: randomUUID(), sha256: 'a'.repeat(64), byteLength: 100 },
    content: { artifactKey: randomUUID(), sha256: 'b'.repeat(64), byteLength: 100 },
    format: 'dotnet-assembly',
    profileId: 'csharp-policy-foundations-v1',
    toolchain: { name: 'roslyn', version: 'c'.repeat(64) },
    runtime: { name: 'dotnet-csharp-policy', version: 'test' },
    adapterVersion: 'csharp-reset-pipe-v3',
    target: { os: process.platform, architecture: process.arch },
    optionsHash: 'c'.repeat(64),
  };
  artifact.content.artifactKey = artifact.artifactId;
  context.artifact = artifact;
  const info = () => ({
    contractVersion: 1,
    gameId: context.gameId,
    playerId: 0,
    runId: context.runId,
    instanceId: randomUUID(),
    hostId: randomUUID(),
    language: 'csharp',
    name: 'reset-test',
    runtime: artifact.runtime,
    adapterVersion: artifact.adapterVersion,
  });
  const first = info();
  let current = first,
    epoch = 0,
    receipt;
  const write = (socket, id, result, error) => {
    if (socket.destroyed) return;
    const bytes = Buffer.from(
      JSON.stringify({ version: 1, id, ok: !error, ...(error ? { error } : { result }) }),
    );
    const header = Buffer.alloc(4);
    header.writeUInt32LE(bytes.length);
    socket.write(Buffer.concat([header, bytes]));
  };
  async function serve(address, handler) {
    const server = net.createServer((socket) => {
      sockets.add(socket);
      socket.on('close', () => sockets.delete(socket));
      socket.on('error', () => {});
      let buffer = Buffer.alloc(0);
      socket.on('data', (chunk) => {
        buffer = Buffer.concat([buffer, chunk]);
        while (buffer.length >= 4 && buffer.length >= 4 + buffer.readUInt32LE(0)) {
          const count = buffer.readUInt32LE(0);
          const command = JSON.parse(buffer.subarray(4, 4 + count));
          buffer = buffer.subarray(4 + count);
          commands.push(command);
          Promise.resolve(handler(command, socket)).catch(() => socket.destroy());
        }
      });
    });
    servers.push(server);
    await new Promise((resolve, reject) => {
      server.once('error', reject);
      server.listen(address, resolve);
    });
  }
  const initialEndpoint = endpoint(),
    initialToken = secret();
  async function turns(address, key, identity) {
    await serve(address, (command, socket) => {
      assert.equal(command.token, key);
      assert.equal(command.artifactId, artifact.artifactId);
      if (command.input.callId === 2 && identity === first) {
        write(socket, command.id, null, {
          status: 'exception',
          code: 'IndexOutOfRangeException',
          hostId: identity.hostId,
          instanceId: identity.instanceId,
          logicalCallId: 2,
          ...(options.directTiming && { officialCall: options.directTiming, executionMs: 501 }),
        });
        return;
      }
      const value = {
        status: options.timeout && command.input.callId === 1 ? 'timeout' : 'ok',
        direction: options.timeout && command.input.callId === 1 ? -1 : 3,
        instanceId: identity.instanceId,
        hostId: identity.hostId,
        executionSettled: true,
        executionMs: options.timeout && command.input.callId === 1 ? 501 : 1,
        inputPreparationMs: 0,
        logs: [],
        droppedLogs: 0,
      };
      if (options.wrongTurnIdentity && epoch > 0) value.instanceId = first.instanceId;
      write(socket, command.id, value);
    });
  }
  await turns(initialEndpoint, initialToken, first);
  const descriptor = {
    gameId: context.gameId,
    playerId: 0,
    runId: context.runId,
    artifact,
    endpoint: endpoint(),
    token: secret(),
    turnEndpoint: initialEndpoint,
    turnToken: initialToken,
    reset: { version: 1, maxResets: 3, preparationMs: 1000 },
  };
  await serve(descriptor.endpoint, async (command, socket) => {
    assert.equal(command.token, descriptor.token);
    if (command.method === 'initialize')
      return write(socket, command.id, {
        info: current,
        epoch: 0,
        turnEndpoint: initialEndpoint,
        turnToken: initialToken,
      });
    if (command.method === 'close')
      return write(socket, command.id, {
        contractVersion: 1,
        runId: context.runId,
        resourcesReleased: !options.cleanupUnconfirmed,
      });
    if (command.method === 'failure') {
      assert.equal(command.input.callId, 2);
      assert.equal(command.input.hostId, first.hostId);
      if (options.failureDisconnect) return socket.destroy();
      receipt = {
        version: 1,
        ticket: randomUUID(),
        epoch: 0,
        gameId: context.gameId,
        playerId: 0,
        runId: context.runId,
        artifactId: artifact.artifactId,
        hostId: first.hostId,
        instanceId: first.instanceId,
        callId: 2,
        classification: options.infrastructure ? 'infrastructure' : 'user',
        status: options.infrastructure ? null : 'exception',
        reason: 'test-failure',
        executionMs: 501,
        ...(options.parentTiming && { officialCall: options.parentTiming }),
        callStarted: !options.infrastructure,
        executionSettled: !options.cleanupUnconfirmed,
        cleanupConfirmed: !options.cleanupUnconfirmed,
        canReset: !options.cleanupUnconfirmed && options.canReset !== false,
        disabledReason: options.canReset === false ? 'reset-limit' : null,
        resets: 0,
        runtime: {
          message: 'failure',
          logs: options.fullLogs ? Array(30).fill('debug') : [],
          droppedLogs: 0,
        },
      };
      return write(socket, command.id, receipt);
    }
    assert.equal(command.method, 'reset');
    assert.equal(command.input.ticket, receipt.ticket);
    assert.equal(command.input.afterCallId, 2);
    if (options.holdReset) await options.holdReset;
    if (socket.destroyed) return;
    epoch = 1;
    if (options.reinitializationFailure || options.resetCleanupUnconfirmed)
      return write(socket, command.id, {
        version: 1,
        state: 'disabled',
        ticket: receipt.ticket,
        epoch: 1,
        afterCallId: 2,
        reason: options.resetCleanupUnconfirmed ? 'cleanup-unconfirmed' : 'reinitialization-failed',
      });
    current = info();
    const nextEndpoint = endpoint(),
      nextToken = secret();
    await turns(nextEndpoint, nextToken, current);
    const ready = {
      version: 1,
      state: 'ready',
      ticket: receipt.ticket,
      epoch: 1,
      afterCallId: 2,
      previousHostId: first.hostId,
      previousInstanceId: first.instanceId,
      info: current,
      turnEndpoint: nextEndpoint,
      turnToken: nextToken,
      resets: 1,
      preparationMs: 10,
    };
    options.mutate?.(ready, first, descriptor);
    write(socket, command.id, ready);
  });
  const runner = new CSharpResetRunner(context, { resolveArtifact: () => descriptor });
  runner.on('transition', (value) => transitions.push(value));
  const move = (callId, position = 0) =>
    runner.move({
      contractVersion: 1,
      gameId: context.gameId,
      playerId: 0,
      runId: context.runId,
      callId,
      map: Array(36).fill(0),
      myPosition: position,
      items: [-1, -1, -1, -1],
    });
  return {
    runner,
    first,
    commands,
    transitions,
    move,
    initialize: () => runner.initialize({ playerNumber: 0, columns: 6, rows: 6 }),
    cleanup: async () => {
      for (const socket of sockets) socket.destroy();
      await Promise.all(servers.map((server) => new Promise((resolve) => server.close(resolve))));
    },
  };
}
async function until(condition) {
  const deadline = Date.now() + 3000;
  while (!condition()) {
    if (Date.now() > deadline) throw new Error('condition timeout');
    await new Promise((resolve) => setTimeout(resolve, 5));
  }
}

test('reset keeps timeout identity, settles a late fatal call once and accepts only authorized new generation', async () => {
  const f = await fixture({ timeout: true });
  try {
    await f.initialize();
    const timeout = await f.move(1);
    assert.equal(timeout.status, 'timeout');
    assert.equal(f.runner.info.instanceId, f.first.instanceId);
    const failed = await f.move(2);
    assert.equal(failed.status, 'exception');
    assert.equal(failed.direction, -1);
    assert.equal(failed.timings.executionMs, 501);
    assert.equal(failed.instanceId, f.first.instanceId);
    await until(() => f.runner.state === 'ready');
    assert.notEqual(f.runner.info.instanceId, f.first.instanceId);
    const next = await f.move(3, 17);
    assert.equal(next.instanceId, f.runner.info.instanceId);
    assert.equal(next.callId, 3);
    assert.equal(f.commands.filter((c) => c.method === 'reset').length, 1);
    assert.equal(
      f.commands.find((c) => c.method === 'move' && c.input.callId === 3).input.myPosition,
      17,
    );
    await f.runner.close();
  } finally {
    await f.cleanup();
  }
});
test('unstarted infrastructure fault never becomes a fabricated user penalty', async () => {
  const f = await fixture({ infrastructure: true });
  try {
    await f.initialize();
    await f.move(1);
    await assert.rejects(
      f.move(2),
      (e) => e instanceof RunnerFault && e.playerRecovery?.classification === 'infrastructure',
    );
    await until(() => f.runner.state === 'ready');
    assert.equal((await f.move(3)).status, 'ok');
    await f.runner.close();
  } finally {
    await f.cleanup();
  }
});

test('a full user log and an exception preserve bounded diagnostics and official timing across reset', async () => {
  const timing = { invoked: true, elapsedNs: 123456, clockFrequencyHz: 1e9 };
  const f = await fixture({ fullLogs: true, directTiming: timing, parentTiming: timing });
  try {
    await f.initialize();
    await f.move(1);
    const failed = await f.move(2);
    assert.equal(failed.status, 'exception');
    assert.equal(failed.logs.length, 30);
    assert.equal(failed.droppedLogs, 1);
    assert.match(failed.logs.at(-1), /failure/);
    assert.deepEqual(failed.timings.officialCall, timing);
    await until(() => f.runner.state === 'ready');
    assert.equal((await f.move(3)).status, 'ok');
    await f.runner.close();
  } finally {
    await f.cleanup();
  }
});

test('the identity-bound direct observation survives a missing lifecycle observation', async () => {
  const timing = { invoked: true, elapsedNs: 654321, clockFrequencyHz: 1e9 };
  const f = await fixture({ infrastructure: true, directTiming: timing });
  try {
    await f.initialize();
    await f.move(1);
    await assert.rejects(f.move(2), (e) => {
      assert.deepEqual(e.playerRecovery.officialCall, timing);
      assert.equal(e.playerRecovery.callStarted, true);
      return e instanceof RunnerFault;
    });
    await f.runner.close();
  } finally {
    await f.cleanup();
  }
});

test('conflicting concrete timings are withheld instead of choosing a winner', async () => {
  const directTiming = { invoked: true, elapsedNs: 123, clockFrequencyHz: 1e9 };
  const f = await fixture({ directTiming, parentTiming: { ...directTiming, elapsedNs: 456 } });
  try {
    await f.initialize();
    await f.move(1);
    const failed = await f.move(2);
    assert.equal(failed.status, 'exception');
    assert.equal(failed.timings.officialCall, undefined);
    await f.runner.close();
  } finally {
    await f.cleanup();
  }
});

test('a lifecycle observation with missing duration does not replace the measured direct one', async () => {
  const timing = { invoked: true, elapsedNs: 123, clockFrequencyHz: 1e9 };
  const f = await fixture({ directTiming: timing, parentTiming: { ...timing, elapsedNs: null } });
  try {
    await f.initialize();
    await f.move(1);
    assert.deepEqual((await f.move(2)).timings.officialCall, timing);
    await f.runner.close();
  } finally {
    await f.cleanup();
  }
});

test('a control-channel disconnect cannot erase the already received direct timing', async () => {
  const directTiming = { invoked: true, elapsedNs: 123, clockFrequencyHz: 1e9 };
  const f = await fixture({ directTiming, failureDisconnect: true });
  try {
    await f.initialize();
    await f.move(1);
    await assert.rejects(f.move(2), (error) => {
      assert.deepEqual(error.officialCall, directTiming);
      assert.equal(error.officialExecutionMs, 501);
      return true;
    });
  } finally {
    await f.cleanup();
  }
});
test('reset limit disables player without requesting another host', async () => {
  const f = await fixture({ canReset: false });
  try {
    await f.initialize();
    await f.move(1);
    assert.equal((await f.move(2)).status, 'exception');
    assert.equal(f.runner.state, 'disabled');
    assert.equal(f.commands.filter((c) => c.method === 'reset').length, 0);
    await f.runner.close();
  } finally {
    await f.cleanup();
  }
});
test('failed reinitialization is terminal for this player', async () => {
  const f = await fixture({ reinitializationFailure: true });
  try {
    await f.initialize();
    await f.move(1);
    await f.move(2);
    await until(() => f.runner.state === 'disabled');
    assert.equal(f.transitions.at(-1).reason, 'reinitialization-failed');
    await f.runner.close();
  } finally {
    await f.cleanup();
  }
});

test('unconfirmed old-host cleanup stops recovery without fabricating a settled result', async () => {
  const f = await fixture({ cleanupUnconfirmed: true });
  try {
    await f.initialize();
    await f.move(1);
    await assert.rejects(f.move(2), (e) => e instanceof RunnerFault && !e.playerRecovery);
    assert.equal(f.transitions.at(-1).state, 'failed');
    assert.equal(f.transitions.at(-1).reason, 'cleanup-unconfirmed');
    assert.equal(f.commands.filter((c) => c.method === 'reset').length, 0);
    await assert.rejects(f.runner.close());
  } finally {
    await f.cleanup();
  }
});

test('unconfirmed replacement cleanup reports isolation failure before reclaiming control', async () => {
  const f = await fixture({ resetCleanupUnconfirmed: true });
  try {
    await f.initialize();
    await f.move(1);
    assert.equal((await f.move(2)).status, 'exception');
    await until(() => f.transitions.some((t) => t.state === 'failed'));
    assert.equal(f.transitions.find((t) => t.state === 'failed').reason, 'cleanup-unconfirmed');
    await f.runner.close();
    assert.equal(
      f.transitions.some((t) => t.state === 'ready'),
      false,
    );
  } finally {
    await f.cleanup();
  }
});
for (const [label, mutate] of [
  ['epoch', (r) => (r.epoch = 2)],
  ['ticket', (r) => (r.ticket = randomUUID())],
  ['logical call', (r) => (r.afterCallId = 3)],
  ['previous generation', (r) => (r.previousHostId = randomUUID())],
  ['same instance', (r, old) => (r.info.instanceId = old.instanceId)],
  ['wrong run', (r) => (r.info.runId = randomUUID())],
  ['reused endpoint', (r, _old, d) => (r.turnEndpoint = d.turnEndpoint)],
])
  test('rejects forged reset ' + label, async () => {
    const f = await fixture({ mutate });
    try {
      await f.initialize();
      await f.move(1);
      await f.move(2);
      await until(() => f.runner.state === 'disabled');
      assert.equal(f.runner.info.instanceId, f.first.instanceId);
      assert.equal(f.commands.filter((c) => c.method === 'close').length, 1);
    } finally {
      await f.cleanup();
    }
  });
test('old instance response after replacement is rejected and reclaimed', async () => {
  const f = await fixture({ wrongTurnIdentity: true });
  try {
    await f.initialize();
    await f.move(1);
    await f.move(2);
    await until(() => f.runner.state === 'ready');
    await assert.rejects(
      f.move(3),
      (e) => e instanceof RunnerFault && e.playerRecovery?.state === 'disabled',
    );
    assert.equal(f.runner.state, 'disabled');
  } finally {
    await f.cleanup();
  }
});
test('close cancels an in-flight reset and prevents late readiness', async () => {
  let release;
  const hold = new Promise((resolve) => (release = resolve));
  const f = await fixture({ holdReset: hold });
  try {
    await f.initialize();
    await f.move(1);
    await f.move(2);
    await until(() => f.commands.some((c) => c.method === 'reset'));
    await assert.rejects(f.move(3));
    await f.runner.close();
    release();
    await new Promise((resolve) => setTimeout(resolve, 20));
    assert.equal(f.runner.state, 'closed');
    assert.equal(
      f.transitions.some((t) => t.state === 'ready'),
      false,
    );
  } finally {
    release();
    await f.cleanup();
  }
});
