import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

// Check experimental evidence, not production language support. A changed result
// requires investigation; these checks never promote a candidate into the registry.
const root = fileURLToPath(new URL('../../', import.meta.url));
const path = resolve(root, process.argv[2] || 'artifacts/runner-stage4/report.json');
const report = JSON.parse(await readFile(path, 'utf8'));
const checks = [];
function check(name, body) {
  body();
  checks.push(name);
}
function find(mode, operation) {
  const value = report.cases.find((item) => item.mode === mode && item.operation === operation);
  assert.ok(value, `${mode}/${operation} missing`);
  return value;
}
function reusable(record) {
  assert.equal(record.sameInstance, true);
  assert.equal(record.next.status, 'ok');
  assert.equal(record.next.direction, 3);
  assert.equal(record.first.pid, record.next.pid);
  assert.equal(record.first.instanceId, record.next.instanceId);
  if (record.mode !== 'javascript-quickjs') {
    assert.equal(record.next.constructions, 1);
    assert.equal(record.next.initializations, 1);
    assert.equal(record.next.saved, 3);
    assert.equal(record.next.calls, 3);
  } else assert.ok(record.next.logs.includes('calls 3 saved 3'));
}

check('complete matrix and no harness errors', () => {
  assert.equal(report.cases.length, 56);
  assert.ok(report.cases.every((item) => item.gate !== 'harness-error'));
  assert.equal(new Set(report.cases.map((item) => item.mode + '/' + item.operation)).size, 56);
  for (const item of report.cases.filter((item) => item.mode !== 'javascript-quickjs'))
    assert.ok(item.exit, 'Every native prototype must be reaped');
});
check('Task cancellation does not stop guest work', () => {
  const item = find('task', 'loop');
  assert.equal(item.gate, 'failed-still-running');
  assert.equal(item.inspection.active, 1);
  assert.ok(item.inspection.heartbeat > item.result.heartbeat);
});
check('native simple-loop success does not conceal catch/finally/native failures', () => {
  for (const mode of ['controlled', 'trace']) {
    reusable(find(mode, 'loop'));
    for (const operation of ['catch-loop', 'finally-loop', 'native'])
      assert.equal(find(mode, operation).gate, 'failed-parent-watchdog');
    assert.equal(find(mode, 'allocate').result.allocationBytes, 40 * 1024 * 1024);
    assert.equal(find(mode, 'file').result.direction, 1);
    assert.equal(find(mode, 'thread').result.direction, 1);
  }
});
check('Wasm real interruption and state preservation', () => {
  for (const mode of ['wasm-raw', 'wasm-repair-stack', 'wasm-stack-first']) {
    for (const operation of ['loop', 'catch-loop', 'finally-loop', 'native']) {
      const item = find(mode, operation);
      assert.equal(item.result.status, 'timeout');
      assert.ok(item.result.elapsedMs >= 490 && item.result.elapsedMs < 1000);
      reusable(item);
    }
    assert.equal(find(mode, 'file').result.direction, 0);
    assert.equal(find(mode, 'allocate').result.direction, -1);
  }
});
check('raw stack corruption is not a valid reusable instance', () => {
  const raw = find('wasm-raw', 'recurse');
  assert.notEqual(raw.result.stackAfterTrap, raw.result.stackBefore);
  assert.notEqual(raw.next.status, 'ok');
  for (const mode of ['wasm-repair-stack', 'wasm-stack-first']) {
    const repaired = find(mode, 'recurse');
    assert.equal(repaired.result.stackAfterCleanup, repaired.result.stackBefore);
    assert.equal(repaired.next.status, 'ok');
  }
});
check('repeated RAII interruption leaks physical guest memory despite stack repair', () => {
  const item = find('wasm-stack-first', 'repeated-raii-timeout');
  assert.equal(item.results.length, 6);
  item.results.forEach((value, index) => {
    assert.equal(value.status, 'timeout');
    assert.equal(value.outstanding_guards, index + 1);
    assert.equal(value.live_bytes, (index + 1) * 1024 * 1024);
    assert.equal(value.stackBefore, value.stackAfterCleanup);
    assert.equal(value.pid, item.next.pid);
    assert.equal(value.instanceId, item.next.instanceId);
    if (index) assert.ok(value.memoryBytes > item.results[index - 1].memoryBytes);
  });
  assert.equal(item.next.status, 'ok');
  assert.equal(item.next.live_bytes, 6 * 1024 * 1024);
});
check('blocking host import is not an interruptible guest instruction', () => {
  assert.equal(find('wasmtime-host-import', 'blocking-host-call').gate, 'failed-parent-watchdog');
});
check('production JS reference and discovered stack fault remain visible', () => {
  for (const operation of ['loop', 'catch-loop', 'finally-loop', 'native'])
    reusable(find('javascript-quickjs', operation));
  assert.equal(find('javascript-quickjs', 'recurse').gate, 'runtime-failure-current-adapter');
  assert.equal(find('javascript-quickjs', 'allocate').result.status, 'exception');
});
check('independent fast response before slow timeout', () => {
  assert.equal(report.independence.length, 2);
  for (const item of report.independence) {
    assert.equal(item.passed, true);
    assert.deepEqual(item.order, ['fast', 'slow']);
    assert.deepEqual(item.statuses, ['timeout', 'ok']);
    assert.equal(item.next.status, 'ok');
  }
});
check('compiler isolation is still required', () => {
  const file = report.preparationCases.find((item) => item.id === 'compiler-file-access');
  assert.equal(file.result, 'accepted');
  assert.equal(file.sentinelRead, true);
  assert.equal(
    report.preparationCases.find((item) => item.id === 'invalid-syntax').result,
    'rejected',
  );
});
check('24 measured cells, 3600 samples, ordered finite percentiles', () => {
  assert.equal(report.benchmarks.length, 24);
  for (const item of report.benchmarks)
    for (const kind of ['execution', 'roundTrip']) {
      const value = item[kind];
      assert.equal(value.samples, 150);
      const sorted = [value.p50Ms, value.p95Ms, value.p99Ms, value.maxMs];
      assert.ok(sorted.every((number) => Number.isFinite(number) && number >= 0));
      assert.deepEqual(
        [...sorted].sort((a, b) => a - b),
        sorted,
      );
    }
});
console.log(
  `${checks.length} evidence checks passed. New-language selection gate remains NOT PASSED.`,
);
