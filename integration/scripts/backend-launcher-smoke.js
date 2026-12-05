import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { dirname, resolve, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { freePort, request } from './backend-integration.js';
import { serviceEnvironment } from './backend-tools.js';
const root = fileURLToPath(new URL('../../', import.meta.url));
const npm =
  process.env.npm_execpath || resolve(dirname(process.execPath), 'node_modules/npm/bin/npm-cli.js');
const parent = resolve(root, 'artifacts');
await mkdir(parent, { recursive: true });
const directory = await mkdtemp(join(parent, 'backend-launcher-'));
const emptyEnvironment = join(directory, 'empty.env');
await writeFile(emptyEnvironment, '');
const operations = await freePort(),
  execution = await freePort(),
  frontend = await freePort();
const environment = {
  ...serviceEnvironment({
    AUTH_MODE: 'mock',
    COINHUNTER_INTERNAL_KEY: randomBytes(32).toString('base64url'),
    Backend__DataRoot: join(directory, 'operations'),
    Backend__ExchangeRoot: join(directory, 'exchange'),
    Backend__ExecutionRoot: join(directory, 'execution'),
  }),
  COINHUNTER_OPERATIONS_URL: `http://127.0.0.1:${operations}`,
  COINHUNTER_EXECUTION_URL: `http://127.0.0.1:${execution}`,
  COINHUNTER_PUBLIC_URL: `http://127.0.0.1:${frontend}`,
  COINHUNTER_FE_HOST: '127.0.0.1',
  COINHUNTER_FE_PORT: String(frontend),
  COINHUNTER_STDIN_CONTROL: 'true',
  DOTENV_CONFIG_PATH: emptyEnvironment,
  ...(process.env.COINHUNTER_BUILD_ROOT
    ? { COINHUNTER_BUILD_ROOT: resolve(process.env.COINHUNTER_BUILD_ROOT) }
    : {}),
  ...(process.env.COINHUNTER_BUILD_CONFIGURATION
    ? { COINHUNTER_BUILD_CONFIGURATION: process.env.COINHUNTER_BUILD_CONFIGURATION }
    : {}),
};

async function run(args, port, route, verify) {
  const command = args.length ? ['start', '--', ...args] : ['start'];
  const child = spawn(process.execPath, [npm, ...command], {
    cwd: root,
    windowsHide: true,
    stdio: ['pipe', 'pipe', 'pipe'],
    env: environment,
  });
  let output = '';
  for (const stream of [child.stdout, child.stderr])
    stream.on('data', (chunk) => {
      output = (output + chunk).slice(-12000);
    });
  const exited = new Promise((resolveExit, reject) => {
    child.once('error', reject);
    child.once('close', resolveExit);
  });
  child.stdin.on('error', () => {});
  try {
    let ready;
    for (let attempt = 0; attempt < 150; attempt++) {
      if (child.exitCode !== null) throw new Error('Launcher failed: ' + output);
      const response = await request(port, route).catch(() => null);
      if (response?.status === 200) {
        ready = response;
        break;
      }
      await new Promise((wait) => setTimeout(wait, 100));
    }
    assert.ok(ready, output);
    await verify(ready);
  } finally {
    child.stdin.end('shutdown\n');
    const timer = setTimeout(() => child.kill(), 25000);
    try {
      assert.equal(await exited, 0, output);
    } finally {
      clearTimeout(timer);
    }
  }
  for (const port of [frontend, operations, execution])
    await assert.rejects(request(port, '/health/live'));
}

try {
  await run([], frontend, '/api/session', async (session) => {
    assert.equal(session.body.mock, true);
    assert.equal((await request(frontend, '/signin')).status, 200);
    assert.equal((await request(execution, '/health/live')).status, 200);
  });
  await run(['--fe'], frontend, '/signin', async () => {
    await assert.rejects(request(operations, '/health/live'));
    await assert.rejects(request(execution, '/health/live'));
  });
  await run(['--be'], operations, '/health/ready', async () => {
    assert.equal((await request(execution, '/health/live')).status, 200);
    await assert.rejects(request(frontend, '/health/live'));
  });
  console.log(
    'PASS npm start: starts both by default, supports --fe and --be, closes owned listeners.',
  );
} finally {
  if (directory.startsWith(parent + '\\') || directory.startsWith(parent + '/'))
    await rm(directory, { recursive: true, force: true });
}
