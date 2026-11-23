import assert from 'node:assert/strict';
import { createInterface } from 'node:readline';
import { CSharpResetRunner } from '../../node/src/runtime/csharp-reset-runner.js';
const input = createInterface({ input: process.stdin });
const { descriptor, scenario } = JSON.parse((await input[Symbol.asyncIterator]().next()).value);
input.close();
const artifact = descriptor.artifact;
const context = {
  contractVersion: 1,
  gameId: descriptor.gameId,
  playerId: descriptor.playerId,
  runId: descriptor.runId,
  language: 'csharp',
  artifact,
  limits: { turnMs: 500, algorithmMemoryBytes: null },
};
const runner = new CSharpResetRunner(context, { resolveArtifact: () => descriptor });
const transitions = [];
runner.on('transition', (event) => transitions.push(event));
const move = (callId) =>
  runner.move({
    contractVersion: 1,
    gameId: context.gameId,
    playerId: context.playerId,
    runId: context.runId,
    callId,
    map: Array(36).fill(0),
    myPosition: 17,
    items: [-1, -1, -1, -1],
  });
async function until(condition) {
  const end = Date.now() + 15000;
  while (!condition()) {
    if (Date.now() > end) throw new Error('Reset did not settle.');
    await new Promise((resolve) => setTimeout(resolve, 10));
  }
}
let result;
try {
  const first = await runner.initialize({ playerNumber: 0, columns: 6, rows: 6 });
  if (scenario === 'watchdog') {
    await assert.rejects(
      move(1),
      (error) =>
        error.playerRecovery?.classification === 'infrastructure' &&
        error.playerRecovery.callStarted === true,
    );
    await until(() => runner.state === 'ready');
    assert.notEqual(runner.info.instanceId, first.instanceId);
    const resumed = await move(2);
    assert.equal(resumed.status, 'ok');
    assert.equal(resumed.callId, 2);
    result = { resumed };
  } else {
    const failed = await move(1);
    assert.equal(failed.status, 'exception');
    await until(() => runner.state === 'disabled');
    assert.equal(
      transitions.at(-1).reason,
      scenario === 'preparation' ? 'reset-infrastructure-unavailable' : 'reinitialization-failed',
    );
    result = { failed };
  }
  const receipt = await runner.close();
  assert.equal(receipt.resourcesReleased, true);
  console.log(JSON.stringify({ scenario, passed: true, transitions, ...result }));
} finally {
  await runner.close().catch(() => {});
}
