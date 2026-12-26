import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { cp, mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { freePort, request } from './backend-integration.js';
import { buildConfiguration, serviceAssembly, serviceEnvironment } from './backend-tools.js';

const root = fileURLToPath(new URL('../../', import.meta.url));
const parent = resolve(root, 'artifacts');
await mkdir(parent, { recursive: true });
const staging = await mkdtemp(join(parent, 'standalone-split-'));
const frontend = join(staging, 'web');
const backend = join(staging, 'game');
const ports = {
  frontend: await freePort(),
  operations: await freePort(),
  execution: await freePort(),
};
const hosts = [];
const wait = (ms) => new Promise((done) => setTimeout(done, ms));
const url = (port) => `http://127.0.0.1:${port}`;

async function copyPackage(name, target, files) {
  await mkdir(target);
  for (const file of ['package.json', 'package-lock.json', ...files])
    await cp(join(root, name, file), join(target, file), { recursive: true });
  const lock = JSON.parse(await readFile(join(target, 'package-lock.json'), 'utf8'));
  for (const [location, metadata] of Object.entries(lock.packages)) {
    if (!location || metadata.dev) continue;
    try {
      await cp(join(root, name, location), join(target, location), { recursive: true });
    } catch (error) {
      if (!metadata.optional || error.code !== 'ENOENT') throw error;
    }
  }
  const requireFromPackage = createRequire(join(target, 'package.json'));
  const localModules = join(target, 'node_modules');
  for (const name of Object.keys(lock.packages[''].dependencies))
    assert.ok(resolve(requireFromPackage.resolve(name)).startsWith(localModules));
}

function launch(cwd, args, settings = {}) {
  const child = spawn(process.execPath, args, {
    cwd,
    windowsHide: true,
    env: {
      ...serviceEnvironment({}, process.env),
      DOTENV_CONFIG_PATH: join(staging, 'empty.env'),
      COINHUNTER_STDIN_CONTROL: 'true',
      COINHUNTER_PUBLIC_URL: url(ports.frontend),
      COINHUNTER_OPERATIONS_URL: url(ports.operations),
      ...settings,
    },
    stdio: ['pipe', 'pipe', 'pipe'],
  });
  let output = '';
  for (const stream of [child.stdout, child.stderr])
    stream.on('data', (data) => {
      output = (output + data).slice(-10000);
    });
  child.stdin.on('error', () => {});
  const closed = new Promise((done, reject) => {
    child.once('error', reject);
    child.once('exit', done);
  });
  const host = { child, closed, output: () => output };
  hosts.push(host);
  return host;
}

async function stop(host) {
  if (host.child.exitCode !== null || host.child.signalCode !== null) return;
  host.child.stdin.end('shutdown\n');
  const timeout = setTimeout(() => host.child.kill(), 25000);
  try {
    assert.equal(await host.closed, 0, host.output());
  } finally {
    clearTimeout(timeout);
  }
}

async function ready(host, port, path, status) {
  for (let attempt = 0; attempt < 180; attempt++) {
    if (host.child.exitCode !== null) throw new Error(host.output());
    const response = await request(port, path).catch(() => null);
    if (response?.status === status) return response;
    await wait(100);
  }
  throw new Error(`${path} never reached ${status}: ${host.output()}`);
}

try {
  await writeFile(join(staging, 'empty.env'), '');
  await Promise.all([
    copyPackage('frontend', frontend, ['server', 'public']),
    copyPackage('backend', backend, ['scripts', 'node', 'contracts', 'shared', 'samples']),
  ]);
  for (const service of [
    'CoinHunter.Execution.Host',
    'CoinHunter.Operations.Api',
    'CoinHunter.CSharp.Host',
  ]) {
    const target = join(backend, 'src', service, 'bin', buildConfiguration, 'net10.0');
    await mkdir(target, { recursive: true });
    await cp(dirname(serviceAssembly(service)), target, { recursive: true });
  }
  const launchFrontend = () =>
    launch(frontend, ['server/start.js'], { COINHUNTER_FE_PORT: String(ports.frontend) });
  const firstFrontend = launchFrontend();
  await ready(firstFrontend, ports.frontend, '/signin', 200);
  assert.equal((await request(ports.frontend, '/shared/characters.js')).status, 200);
  assert.equal((await request(ports.frontend, '/code-editor.js')).status, 200);
  assert.equal((await request(ports.frontend, '/health/ready')).status, 503);

  const engine = launch(backend, ['scripts/backend.js', 'start'], {
    AUTH_MODE: 'mock',
    DOTNET_ENVIRONMENT: 'Development',
    COINHUNTER_BUILD_CONFIGURATION: buildConfiguration,
    COINHUNTER_EXECUTION_URL: url(ports.execution),
  });
  await ready(engine, ports.operations, '/health/ready', 200);
  await ready(firstFrontend, ports.frontend, '/health/ready', 204);
  const login = await request(ports.frontend, '/api/auth/mock', {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ email: 'tester@company.test' }),
  });
  assert.equal(login.status, 200, login.text);
  const cookie = login.headers['set-cookie'].map((entry) => entry.split(';')[0]).join('; ');

  const maps = await request(ports.frontend, '/api/maps');
  const example = await request(ports.frontend, '/api/example');
  assert.equal(example.status, 200);
  const matchOptions = {
    mapId: maps.body.maps[0].id,
    mapRevision: maps.body.maps[0].revision,
    dummyCount: 0,
    blackMatter: false,
    destroyWalls: false,
  };
  const staleMap = await request(ports.frontend, '/api/matches/prepare', {
    method: 'POST',
    headers: {
      cookie,
      'content-type': 'text/plain',
      'x-coinhunter-options': JSON.stringify({
        ...matchOptions,
        mapRevision: matchOptions.mapRevision + 1,
      }),
    },
    body: example.text,
  });
  assert.equal(staleMap.status, 409, staleMap.text);
  assert.equal(staleMap.body.code, 'match_map_changed');
  const game = await request(ports.frontend, '/api/matches/prepare', {
    method: 'POST',
    headers: {
      cookie,
      'content-type': 'text/plain',
      'idempotency-key': randomUUID(),
      'x-coinhunter-options': JSON.stringify(matchOptions),
    },
    body: example.text,
  });
  assert.equal(game.status, 201, game.text);
  const match = '/api/matches/' + game.body.id;

  await stop(firstFrontend);
  assert.equal((await request(ports.operations, '/health/ready')).status, 200);
  const restartedFrontend = launchFrontend();
  await ready(restartedFrontend, ports.frontend, '/health/ready', 204);
  assert.equal(
    (await request(ports.frontend, '/api/session', { headers: { cookie } })).body.user.email,
    'tester@company.test',
  );
  const stream = request(ports.frontend, match + '/events', { headers: { cookie } });
  const started = await request(ports.frontend, match + '/start', {
    method: 'POST',
    headers: { cookie },
  });
  assert.equal(started.status, 200, started.text);
  assert.equal(
    (await request(ports.frontend, match, { method: 'DELETE', headers: { cookie } })).status,
    200,
  );
  const events = await stream;
  assert.match(events.headers['content-type'], /text\/event-stream/);
  assert.match(events.text, /event: snapshot/);
  console.log(
    'PASS isolated FE/BE packages: startup, mock session, source upload, SSE and FE restart with BE still running.',
  );

  const history = () => request(ports.frontend, '/api/history', { headers: { cookie } });
  const beforeTest = await history();
  assert.equal(beforeTest.status, 200, beforeTest.text);
  assert.ok(beforeTest.body.history.some((entry) => entry.id === game.body.id));
  const testGame = await request(ports.frontend, '/api/matches/prepare', {
    method: 'POST',
    headers: {
      cookie,
      'content-type': 'text/plain',
      'x-coinhunter-options': JSON.stringify({ ...matchOptions, workbenchTest: true }),
    },
    body: example.text,
  });
  assert.equal(testGame.status, 201, testGame.text);
  const testPath = '/api/matches/' + testGame.body.id;
  const startedTest = await request(ports.frontend, testPath + '/start', {
    method: 'POST',
    headers: { cookie },
  });
  assert.equal(startedTest.status, 200, startedTest.text);
  const stoppedTest = await request(ports.frontend, testPath, {
    method: 'DELETE',
    headers: { cookie },
  });
  assert.equal(stoppedTest.status, 200, stoppedTest.text);
  const testResult = await request(ports.frontend, testPath, { headers: { cookie } });
  assert.equal(testResult.status, 200, testResult.text);
  assert.equal(testResult.body.game.status, 'finished');
  assert.equal(typeof testResult.body.game.players[0].score, 'number');
  const afterTest = await history();
  assert.equal(afterTest.status, 200, afterTest.text);
  assert.deepEqual(afterTest.body.history, beforeTest.body.history);
  console.log('PASS workbench test results are available without creating a history entry.');
} finally {
  try {
    for (const host of hosts.reverse()) await stop(host);
  } finally {
    if (dirname(staging) === parent) await rm(staging, { recursive: true, force: true });
  }
}
