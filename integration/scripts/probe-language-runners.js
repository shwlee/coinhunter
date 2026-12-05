import { spawn, execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { createInterface } from 'node:readline';
import { readFile, writeFile, mkdir } from 'node:fs/promises';
import { resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { performance } from 'node:perf_hooks';
import { createHash } from 'node:crypto';
import { platform, release, cpus } from 'node:os';
import { runDotnet } from './backend-tools.js';
import { algorithmHostEnvironment } from '../../backend/node/src/runtime/player-process.js';
import { JavaScriptArtifacts } from '../../backend/node/src/runtime/javascript-artifacts.js';
import { createJavaScriptRegistry } from '../../backend/node/src/runtime/runner-registry.js';
import { ALGORITHM_MEMORY_LIMIT_BYTES } from '../../backend/node/src/runtime/policy.js';
import { randomUUID } from 'node:crypto';

// No production registry/source store/API or user code is involved in these experiments.
const root = fileURLToPath(new URL('../../', import.meta.url));
const output = resolve(root, 'artifacts/runner-stage4');
const probe = resolve(root, 'backend/probes/stage4');
const tools = resolve(root, 'artifacts/runner-stage4-tools');
const lock = JSON.parse(await readFile(resolve(probe, 'tools.lock.json'), 'utf8'));
const execute = promisify(execFile);
await mkdir(output, { recursive: true });
await mkdir(resolve(root, 'artifacts/nuget-empty-feed'), { recursive: true });
await writeFile(resolve(output, 'probe-sentinel.txt'), 'synthetic-stage4');
const clang = resolve(tools, lock.wasiSdk.directory, 'bin/clang++.exe');
const python = process.env.COINHUNTER_PROBE_PYTHON || 'python';
const buildRoot = resolve(root, 'artifacts/runner-stage4-dotnet');
const project = 'probes/stage4/dotnet/RunnerProbe.csproj';
await runDotnet(
  [
    'restore',
    project,
    '--source',
    resolve(root, 'artifacts/nuget-empty-feed'),
    '-p:ArtifactsPath=' + buildRoot,
  ],
  { quiet: true },
);
await runDotnet(['build', project, '--no-restore', '-p:ArtifactsPath=' + buildRoot], {
  quiet: true,
});
const flags = [
  '--target=wasm32-wasip1',
  '-mexec-model=reactor',
  '-O2',
  '-fwasm-exceptions',
  '-mllvm',
  '-wasm-use-legacy-eh=false',
  '-lunwind',
  '-Wl,--export=__stack_pointer',
  '-Wl,--max-memory=33554432',
  '-Wl,-z,stack-size=262144',
];
for (const [file, extra] of [
  ['cpp-player.wasm', []],
  ['cpp-stack-first.wasm', ['-Wl,--stack-first']],
])
  await execute(
    clang,
    [resolve(probe, 'cpp_player.cpp'), '-o', resolve(output, file), ...flags, ...extra],
    { cwd: root, windowsHide: true, timeout: 30000 },
  );
const compilerVersion = (await execute(clang, ['--version'], { windowsHide: true })).stdout.split(
  '\n',
)[0];
console.log('Prepared trusted C# DLL and two C++ Wasm reactor profiles.');

class ProbeProcess {
  constructor(mode, columns = 20, rows = 16) {
    const dotnet = ['task', 'controlled'].includes(mode);
    const args = dotnet
      ? [
          resolve(buildRoot, 'bin/RunnerProbe/debug/RunnerProbe.dll'),
          mode,
          String(columns),
          String(rows),
        ]
      : ['-I', resolve(probe, 'python_host.py'), mode, String(columns), String(rows)];
    this.mode = mode;
    this.sequence = 0;
    this.stderr = '';
    this.queue = [];
    this.waiters = [];
    const env = {
      ...algorithmHostEnvironment(),
      PROCESSOR_ARCHITECTURE:
        process.arch === 'x64' ? 'AMD64' : process.arch === 'arm64' ? 'ARM64' : 'x86',
    };
    this.child = spawn(dotnet ? 'dotnet' : python, args, {
      cwd: root,
      env,
      stdio: ['pipe', 'pipe', 'pipe'],
      windowsHide: true,
    });
    this.child.stderr.on('data', (buffer) => {
      this.stderr = (this.stderr + buffer.toString()).slice(-5000);
    });
    this.child.stdin.on('error', () => {});
    const lines = createInterface({ input: this.child.stdout });
    lines.on('line', (line) => {
      let value;
      try {
        value = JSON.parse(line);
      } catch {
        this.protocolFailure = true;
        return;
      }
      const waiter = this.waiters.shift();
      if (waiter) waiter.resolve(value);
      else this.queue.push(value);
    });
    this.closed = new Promise((resolveClose) =>
      this.child.once('close', (code, signal) => {
        this.exit = { code, signal };
        for (const waiter of this.waiters.splice(0))
          waiter.reject(Object.assign(new Error('probe-exited'), { code: 'probe-exited' }));
        resolveClose();
      }),
    );
    this.child.on('error', () => {
      this.protocolFailure = true;
    });
  }
  async next(timeoutMs) {
    if (this.queue.length) return this.queue.shift();
    if (this.exit) throw Object.assign(new Error('probe-exited'), { code: 'probe-exited' });
    let timer;
    try {
      return await Promise.race([
        new Promise((resolve, reject) => this.waiters.push({ resolve, reject })),
        new Promise((_, reject) => {
          timer = setTimeout(
            () => reject(Object.assign(new Error('probe-watchdog'), { code: 'probe-watchdog' })),
            timeoutMs,
          );
        }),
      ]);
    } finally {
      clearTimeout(timer);
    }
  }
  async ready() {
    const value = await this.next(10000);
    if (!value.ready) throw new Error('invalid-ready');
    this.identity = value;
    return value;
  }
  async request(operation, map = Array(320).fill(0), timeoutMs = 1500) {
    const callId = ++this.sequence;
    const started = performance.now();
    this.child.stdin.write(
      JSON.stringify({ callId, operation, map, position: 0, items: [-1, -1, -1, -1] }) + '\n',
    );
    const result = await this.next(timeoutMs);
    if (
      result.callId !== callId ||
      result.pid !== this.identity.pid ||
      result.instanceId !== this.identity.instanceId
    )
      throw new Error('invalid-correlation');
    return { ...result, roundTripMs: performance.now() - started };
  }
  async close() {
    if (!this.exit) {
      this.child.stdin.end(JSON.stringify({ operation: 'close', callId: ++this.sequence }) + '\n');
      const timer = setTimeout(() => this.child.kill('SIGKILL'), 150);
      try {
        await this.closed;
      } finally {
        clearTimeout(timer);
      }
    }
    return this.exit;
  }
}
const report = {
  schemaVersion: 1,
  measuredAt: new Date().toISOString(),
  scope: 'Trusted stage-4 feasibility; no supported-language registration',
  environment: {
    node: process.version,
    os: platform(),
    release: release(),
    cpu: cpus()[0]?.model,
    compiler: compilerVersion,
  },
  tools: lock,
  timingBoundary:
    'RoundTrip includes caller serialization, IPC, guest call and reply. Source builds precede ready; Wasmtime module JIT precedes ready, C# JIT is lazy. 30 warmups precede 150 samples. JS execution includes guest JSON.parse, C++ input packing and native-host JSON parsing are outside their execution timers: execution percentiles are NOT language-equivalent. JS uses the production adapter while native probes do not yet have the same full contract validation: not a fairness certification or speed ranking.',
  watchdog:
    '1500ms parent deadline; killed probe or live abandoned work is FAILED, not a valid 500ms timeout. Failed experiment cleanup never authorizes game-turn process replacement.',
  cases: [],
  benchmarks: [],
};
const modes = ['task', 'controlled', 'trace', 'wasm-raw', 'wasm-repair-stack', 'wasm-stack-first'];
for (const mode of modes)
  for (const operation of [
    'loop',
    'catch-loop',
    'finally-loop',
    'native',
    'recurse',
    'allocate',
    'file',
    'thread',
    'socket',
  ]) {
    if (mode.startsWith('wasm') && ['thread', 'socket'].includes(operation)) continue;
    const child = new ProbeProcess(mode);
    const record = { mode, operation };
    try {
      record.identity = await child.ready();
      record.first = await child.request('normal');
      record.result = await child.request(operation);
      if (record.result.status === 'wait-expired-still-running') {
        await new Promise((resolveDelay) => setTimeout(resolveDelay, 75));
        record.inspection = await child.request('inspect');
        record.gate = 'failed-still-running';
      } else {
        record.next = await child.request('normal');
        record.sameInstance =
          record.first.instanceId === record.next.instanceId &&
          record.first.pid === record.next.pid &&
          record.next.constructions === 1 &&
          record.next.initializations === 1;
        record.gate =
          record.result.status === 'timeout' && record.sameInstance && record.next.direction === 3
            ? 'basic-timeout-reuse-pass'
            : 'observed';
      }
    } catch (error) {
      record.gate =
        error.code === 'probe-watchdog'
          ? 'failed-parent-watchdog'
          : error.code === 'probe-exited'
            ? 'failed-process-exit'
            : 'harness-error';
      record.error = error.code || error.message;
      record.diagnostic = child.stderr;
    } finally {
      record.exit = await child.close();
    }
    report.cases.push(record);
    await writeFile(resolve(output, 'report.json'), JSON.stringify(report, null, 2) + '\n');
    console.log(`${mode} ${operation}: ${record.gate}`);
  }
// Repeat a normal RAII allocation interrupted mid-scope. Stack repair must not
// be mistaken for destructor/heap reclamation or a guest-object rollback.
{
  const child = new ProbeProcess('wasm-stack-first');
  const record = { mode: 'wasm-stack-first', operation: 'repeated-raii-timeout', results: [] };
  try {
    record.identity = await child.ready();
    for (let i = 0; i < 6; i++) record.results.push(await child.request('finally-loop'));
    record.next = await child.request('normal');
    record.gate =
      record.results.at(-1).live_bytes > 0 ? 'conditional-raii-resources-retained' : 'observed';
  } finally {
    record.exit = await child.close();
  }
  report.cases.push(record);
  console.log('C++ repeated RAII timeout: ' + record.gate);
}
{
  const child = new ProbeProcess('wasm-blocking-host');
  const record = { mode: 'wasmtime-host-import', operation: 'blocking-host-call' };
  try {
    record.identity = await child.ready();
    record.result = await child.request('native');
    record.gate = 'observed';
  } catch (error) {
    record.gate = error.code === 'probe-watchdog' ? 'failed-parent-watchdog' : 'harness-error';
    record.error = error.code || error.message;
  } finally {
    record.exit = await child.close();
  }
  report.cases.push(record);
  console.log('Wasm blocking import: ' + record.gate);
}

async function javascriptSession(body, columns = 20, rows = 16) {
  const artifacts = new JavaScriptArtifacts();
  const source = `module.exports=class { initialize(n,c,r){this.calls=0;this.saved=0;} getName(){return 'stage4-js';} moveNext(map,position,items){this.calls++;${body}} }`;
  const context = {
    contractVersion: 1,
    gameId: randomUUID(),
    playerId: 0,
    runId: randomUUID(),
    language: 'javascript',
    artifact: await artifacts.register(source),
    limits: { turnMs: 500, algorithmMemoryBytes: ALGORITHM_MEMORY_LIMIT_BYTES },
  };
  const runner = createJavaScriptRegistry({ resolveArtifact: artifacts.resolve }).create(context);
  try {
    await runner.initialize({ playerNumber: 0, columns, rows });
  } catch (error) {
    await runner.close();
    throw error;
  }
  let sequence = 0;
  return {
    runner,
    async move(map) {
      const before = performance.now();
      const result = await runner.move({
        contractVersion: 1,
        gameId: context.gameId,
        playerId: 0,
        runId: context.runId,
        callId: ++sequence,
        map,
        myPosition: 0,
        items: [-1, -1, -1, -1],
      });
      return {
        ...result,
        elapsedMs: result.timings.executionMs,
        roundTripMs: performance.now() - before,
        pid: runner.host.pid,
      };
    },
  };
}
const jsBody = `const operation=map[0]; if(operation!==0)this.saved=3; debug.print('calls',this.calls,'saved',this.saved);
 if(operation===10)while(true){};
 if(operation===30){try{while(true){}}catch(e){while(true){}}}
 if(operation===100){try{while(true){}}finally{while(true){}}}
 if(operation===200)/^(a+)+$/.test('a'.repeat(30)+'!');
 if(operation===500){function recurse(){return 1+recurse();}return recurse();}
 if(operation===-1)new Array(100000000).fill(1);
 return this.saved===3?3:2;`;
for (const [operation, flag] of [
  ['loop', 10],
  ['catch-loop', 30],
  ['finally-loop', 100],
  ['native', 200],
  ['recurse', 500],
  ['allocate', -1],
]) {
  const session = await javascriptSession(jsBody);
  const record = { mode: 'javascript-quickjs', operation };
  try {
    record.first = await session.move(Array(320).fill(0));
    const map = Array(320).fill(0);
    map[0] = flag;
    record.result = await session.move(map);
    record.next = await session.move(Array(320).fill(0));
    record.sameInstance =
      record.first.instanceId === record.next.instanceId &&
      record.first.pid === record.next.pid &&
      record.next.logs.includes('calls 3 saved 3');
    record.gate =
      record.result.status === 'timeout' && record.sameInstance
        ? 'basic-timeout-reuse-pass'
        : 'observed';
  } catch (error) {
    record.gate = 'runtime-failure-current-adapter';
    record.error = error.code || error.message;
  } finally {
    await session.runner.close();
  }
  report.cases.push(record);
  await writeFile(resolve(output, 'report.json'), JSON.stringify(report, null, 2) + '\n');
  console.log('javascript-quickjs ' + operation + ': ' + record.gate);
}
report.independence = [];
{
  const slow = new ProbeProcess('controlled'),
    fast = new ProbeProcess('trace');
  const order = [];
  try {
    await Promise.all([slow.ready(), fast.ready()]);
    const results = await Promise.all([
      slow.request('loop').then((result) => {
        order.push('slow');
        return result;
      }),
      fast.request('normal').then((result) => {
        order.push('fast');
        return result;
      }),
    ]);
    report.independence.push({
      pair: 'C# controlled / CPython trace, separate persistent processes',
      order,
      statuses: results.map((result) => result.status),
      passed: order[0] === 'fast' && results[0].status === 'timeout',
      next: await slow.request('normal'),
    });
  } finally {
    await Promise.all([slow.close(), fast.close()]);
  }
}
{
  const slow = new ProbeProcess('wasm-stack-first'),
    fast = await javascriptSession('return 2;');
  const order = [];
  try {
    await slow.ready();
    const results = await Promise.all([
      slow.request('loop').then((result) => {
        order.push('slow');
        return result;
      }),
      fast.move(Array(320).fill(0)).then((result) => {
        order.push('fast');
        return result;
      }),
    ]);
    report.independence.push({
      pair: 'C++ Wasmtime / JS QuickJS, separate persistent processes',
      order,
      statuses: results.map((result) => result.status),
      passed: order[0] === 'fast' && results[0].status === 'timeout',
      next: await slow.request('normal'),
    });
  } finally {
    await Promise.all([slow.close(), fast.runner.close()]);
  }
}
report.preparationCases = [];
for (const [id, source, preprocess] of [
  ['invalid-syntax', 'int invalid( {', false],
  ['threads', '#include <thread>\nint main(){ std::thread t([]{});t.join();}', false],
  ['socket', '#include <sys/socket.h>\nint main(){return socket(AF_INET,SOCK_STREAM,0);}', false],
  [
    'compiler-file-access',
    '#include "' + resolve(output, 'probe-sentinel.txt').replaceAll('\\', '/') + '"',
    true,
  ],
]) {
  const path = resolve(output, id + '.cpp');
  await writeFile(path, source);
  try {
    const value = await execute(
      clang,
      preprocess
        ? [path, '-E', '-P', '--target=wasm32-wasip1']
        : [path, '-o', resolve(output, id + '.wasm'), ...flags],
      { cwd: root, windowsHide: true, timeout: 10000 },
    );
    report.preparationCases.push({
      id,
      result: 'accepted',
      sentinelRead: preprocess && value.stdout.includes('synthetic-stage4'),
      scope: preprocess
        ? 'preprocessor-owned-sentinel-only'
        : 'compile-link-only-not-runtime-proof',
    });
  } catch (error) {
    report.preparationCases.push({
      id,
      result: error.killed ? 'compiler-watchdog' : 'rejected',
      exitCode: error.code,
      diagnostic: String(error.stderr || '').slice(-1500),
    });
  }
}
const stats = (values) => {
  const sorted = [...values].sort((a, b) => a - b);
  return {
    samples: sorted.length,
    p50Ms: sorted[Math.ceil(sorted.length * 0.5) - 1],
    p95Ms: sorted[Math.ceil(sorted.length * 0.95) - 1],
    p99Ms: sorted[Math.ceil(sorted.length * 0.99) - 1],
    maxMs: sorted.at(-1),
  };
};
for (const [columns, rows] of [
  [12, 10],
  [20, 16],
  [40, 30],
])
  for (const operation of ['normal', 'read']) {
    const body =
      operation === 'read'
        ? 'let sum=position;for(let i=0;i<map.length;i++)sum+=map[i];for(let i=0;i<items.length;i++)sum+=items[i];this.saved=sum;return sum&3;'
        : 'return 2;';
    const session = await javascriptSession(body, columns, rows);
    try {
      const map = Array.from({ length: columns * rows }, (_, i) => (i % 17 === 0 ? 10 : 0));
      for (let i = 0; i < 30; i++) await session.move(map);
      const samples = [];
      for (let i = 0; i < 150; i++) samples.push(await session.move(map));
      report.benchmarks.push({
        mode: 'javascript-quickjs',
        operation,
        columns,
        rows,
        execution: stats(samples.map((item) => item.elapsedMs)),
        roundTrip: stats(samples.map((item) => item.roundTripMs)),
        pid: session.runner.host.pid,
        instanceId: session.runner.info.instanceId,
      });
    } finally {
      await session.runner.close();
    }
  }
for (const mode of ['controlled', 'trace', 'wasm-stack-first'])
  for (const [columns, rows] of [
    [12, 10],
    [20, 16],
    [40, 30],
  ])
    for (const operation of ['normal', 'read']) {
      const child = new ProbeProcess(mode, columns, rows);
      try {
        await child.ready();
        const map = Array.from({ length: columns * rows }, (_, i) => (i % 17 === 0 ? 10 : 0));
        const checked = async () => {
          const value = await child.request(operation, map);
          if (value.status !== 'ok' || value.direction < -1 || value.direction > 3)
            throw new Error('invalid-benchmark-result');
          return value;
        };
        for (let i = 0; i < 30; i++) await checked();
        const samples = [];
        for (let i = 0; i < 150; i++) samples.push(await checked());
        report.benchmarks.push({
          mode,
          operation,
          columns,
          rows,
          execution: stats(samples.map((item) => item.elapsedMs)),
          roundTrip: stats(samples.map((item) => item.roundTripMs)),
          pid: child.identity.pid,
          instanceId: child.identity.instanceId,
        });
      } finally {
        await child.close();
      }
    }
report.sourceHashes = Object.fromEntries(
  await Promise.all(
    ['dotnet/Program.cs', 'python_host.py', 'python_player.py', 'cpp_player.cpp'].map(
      async (file) => [
        file,
        createHash('sha256')
          .update(await readFile(resolve(probe, file)))
          .digest('hex'),
      ],
    ),
  ),
);
await writeFile(resolve(output, 'report.json'), JSON.stringify(report, null, 2) + '\n');
if (report.cases.some((record) => record.gate === 'harness-error'))
  throw new Error('Probe harness error; do not use report as a language gate');
console.log(
  `Report: artifacts/runner-stage4/report.json; ${report.cases.length} cases, ${report.benchmarks.length} benchmark cells. Production support unchanged.`,
);
