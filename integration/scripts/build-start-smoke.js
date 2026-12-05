import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdir, mkdtemp, readFile, stat, writeFile } from 'node:fs/promises';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { freePort, request } from './backend-integration.js';
import { serviceEnvironment } from './backend-tools.js';

// Real launcher tests with isolated ports/builds/data. No user .env is loaded.
const root = fileURLToPath(new URL('../../', import.meta.url));
await mkdir(resolve(root, 'artifacts'), { recursive: true });
const directory = await mkdtemp(resolve(root, 'artifacts/build-start-'));
const emptyEnvironment = join(directory, 'empty.env');
await writeFile(emptyEnvironment, '');
const npm =
  process.env.npm_execpath || resolve(dirname(process.execPath), 'node_modules/npm/bin/npm-cli.js');
const loader = join(directory, 'runtime-only-loader.mjs');
await writeFile(
  loader,
  `export async function resolve(specifier,context,next){
 if(['prettier','esbuild'].includes(specifier)||specifier.endsWith('/backend-content.js')||specifier==='./backend-content.js')throw new Error('Build dependency loaded during runtime: '+specifier);
 return next(specifier,context);
}`,
);
const checks = [];
const outputs = {};
const buildRoot = join(directory, 'build');

function launch(args, env) {
  const child = spawn(process.execPath, args, {
    cwd: resolve(root, 'integration'),
    env,
    windowsHide: true,
    stdio: ['pipe', 'pipe', 'pipe'],
  });
  let output = '';
  for (const stream of [child.stdout, child.stderr])
    stream.on('data', (chunk) => {
      output = (output + chunk).slice(-20000);
    });
  child.stdin.on('error', () => {});
  const exited = new Promise((done, reject) => {
    child.once('error', reject);
    child.once('exit', (code) => done(code));
  });
  return { child, exited, output: () => output };
}
async function environment(configuration = 'Debug', overrides = {}) {
  const operations = await freePort(),
    execution = await freePort(),
    frontend = await freePort();
  return {
    ...serviceEnvironment({
      AUTH_MODE: 'mock',
      Backend__Languages__CSharpBetaEnabled: 'false',
      Backend__CSharpValidation__Enabled: 'false',
      Backend__CSharpGameCandidate__Enabled: 'false',
      Backend__CSharpValidation__HostAssembly: '',
      Backend__DataRoot: join(directory, configuration, 'operations'),
      Backend__ExchangeRoot: join(directory, configuration, 'exchange'),
      Backend__ExecutionRoot: join(directory, configuration, 'execution'),
    }),
    DOTENV_CONFIG_PATH: emptyEnvironment,
    COINHUNTER_BUILD_ROOT: buildRoot,
    COINHUNTER_BUILD_CONFIGURATION: configuration,
    COINHUNTER_OPERATIONS_URL: `http://127.0.0.1:${operations}`,
    COINHUNTER_EXECUTION_URL: `http://127.0.0.1:${execution}`,
    COINHUNTER_PUBLIC_URL: `http://127.0.0.1:${frontend}`,
    ...overrides,
  };
}
async function finish(process, expected = 0) {
  const code = await process.exited;
  assert.equal(code, expected, process.output());
  return process.output();
}
async function fingerprints(configuration) {
  const files = [
    ...['CoinHunter.Execution.Host', 'CoinHunter.Operations.Api', 'CoinHunter.CSharp.Host'].map(
      (name) => join(buildRoot, 'bin', name, configuration.toLowerCase(), name + '.dll'),
    ),
    resolve(root, 'frontend/public/generated/code-editor.js'),
    resolve(root, 'backend/contracts/generated/game-content.json'),
    resolve(root, 'backend/contracts/generated/algorithm-preflight.json'),
  ];
  return Promise.all(
    files.map(async (file) => ({
      file,
      sha256: createHash('sha256')
        .update(await readFile(file))
        .digest('hex'),
      modified: (await stat(file)).mtimeMs,
    })),
  );
}
async function server(command, configuration, { dev = false, web = true } = {}) {
  const env = await environment(configuration);
  if (!dev) env.NODE_OPTIONS = `--experimental-loader=${pathToFileURL(loader).href}`;
  const before = !dev ? await fingerprints(configuration) : null;
  const running = launch([npm, 'run', command], env);
  const publicPort = Number(new URL(env.COINHUNTER_PUBLIC_URL).port);
  const operationsPort = Number(new URL(env.COINHUNTER_OPERATIONS_URL).port);
  const executionPort = Number(new URL(env.COINHUNTER_EXECUTION_URL).port);
  try {
    let ready = false;
    for (let attempt = 0; attempt < 450; attempt++) {
      if (running.child.exitCode !== null) throw new Error(running.output());
      try {
        const response = await request(
          web ? publicPort : operationsPort,
          web ? '/api/session' : '/health/ready',
        );
        if (response.status === 200 && running.output().includes('split backend started')) {
          ready = true;
          break;
        }
      } catch {
        /* Host is still starting. */
      }
      await new Promise((done) => setTimeout(done, 100));
    }
    assert.ok(ready, running.output());
    if (web) assert.equal((await request(publicPort, '/code-editor.js')).status, 200);
    if (!dev)
      assert.deepEqual(await fingerprints(configuration), before, 'Runtime modified build outputs');
    running.child.stdin.end('shutdown\n');
    const timer = setTimeout(() => running.child.kill(), 25000);
    try {
      await finish(running);
    } finally {
      clearTimeout(timer);
    }
    for (const port of web
      ? [publicPort, operationsPort, executionPort]
      : [operationsPort, executionPort])
      await assert.rejects(request(port, '/health/live'));
    const output = running.output();
    assert.equal(/Build dependency loaded during runtime/.test(output), false, output);
    outputs[command + ':' + configuration] = {
      exited: 0,
      restoredOrBuilt: /CoinHunter\.Contracts ->/.test(output),
      unchangedBuildOutputs: !dev,
    };
    if (dev) assert.ok(outputs[command + ':' + configuration].restoredOrBuilt, output);
    else assert.equal(outputs[command + ':' + configuration].restoredOrBuilt, false, output);
    checks.push(
      `${command} ${configuration}: ready, ${dev ? 'build before run' : 'no build/import/write'}, all owned listeners closed`,
    );
    return env;
  } finally {
    if (running.child.exitCode === null && running.child.signalCode === null) {
      running.child.stdin.end('shutdown\n');
      await running.exited;
    }
  }
}

// Missing artifacts must fail without producing data or invoking a compiler.
const missingEnv = await environment('Debug', {
  COINHUNTER_BUILD_ROOT: join(directory, 'missing'),
  NODE_OPTIONS: `--experimental-loader=${pathToFileURL(loader).href}`,
});
const missing = await finish(launch([npm, 'start'], missingEnv), 1);
assert.match(missing, /npm run build/);
assert.equal(/Build dependency loaded during runtime/.test(missing), false);
await assert.rejects(stat(join(directory, 'Debug/operations')), { code: 'ENOENT' });
checks.push(
  'npm start with missing DLLs fails before service/data creation and gives build instructions',
);
const invalid = await finish(
  launch(['scripts/start.js'], { ...missingEnv, COINHUNTER_BUILD_CONFIGURATION: 'Other' }),
  1,
);
assert.match(invalid, /must be Debug or Release/);
checks.push('invalid build configuration rejected before launch');

const debugEnv = await environment();
const built = await finish(launch([npm, 'run', 'build'], debugEnv));
assert.match(built, /CoinHunter\.Contracts ->/);
assert.ok((await fingerprints('Debug')).length === 6);
checks.push('npm run build creates FE, generated content and isolated Debug DLLs');
const startedEnvironment = await server('start', 'Debug');
await server('backend:start', 'Debug', { web: false });
await server('backend:web', 'Debug');
const beforeMaintenance = await fingerprints('Debug');
const maintenance = await finish(
  launch([npm, 'run', 'backend:maintenance', '--', 'inspect'], {
    ...startedEnvironment,
    NODE_OPTIONS: `--experimental-loader=${pathToFileURL(loader).href}`,
  }),
);
assert.equal(/CoinHunter\.Contracts ->/.test(maintenance), false);
assert.deepEqual(await fingerprints('Debug'), beforeMaintenance);
checks.push('maintenance inspect uses existing DLLs without build tools or output changes');
await server('dev', 'Debug', { dev: true });
await server('backend:dev', 'Debug', { dev: true, web: false });

const release = await finish(launch([npm, 'run', 'build'], await environment('Release')));
assert.match(release, /[\\/]release[\\/]/);
await server('start', 'Release');
checks.push('Release build and start use the same isolated output configuration');
await writeFile(
  resolve(root, 'artifacts/build-start-smoke.json'),
  JSON.stringify(
    {
      at: new Date().toISOString(),
      directory,
      checks,
      outputs,
      passed: true,
      userConfigurationModified: false,
    },
    null,
    2,
  ),
);
console.log(
  `Build/start separation: ${checks.length} checks passed; no-build starts preserve outputs and reject compiler dependencies.`,
);
