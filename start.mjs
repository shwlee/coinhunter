import { spawn } from 'node:child_process';
import { resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';

const args = process.argv.slice(2);
const [mode] = args;
if (args.length > 1 || (mode !== undefined && !['--fe', '--be'].includes(mode))) {
  console.error('사용법: npm start [-- --fe | -- --be]');
  process.exit(1);
}

const backendOnly = new Set([
  'AUTH_MODE',
  'MOCK_COMPANY_DOMAIN',
  'DOTENV_CONFIG_PATH',
  'COINHUNTER_INTERNAL_KEY',
  'COINHUNTER_EXECUTION_URL',
  'COINHUNTER_BUILD_ROOT',
  'COINHUNTER_BUILD_CONFIGURATION',
]);
const frontendEnv = Object.fromEntries(
  Object.entries(process.env).filter(([key]) => {
    const name = key.toUpperCase();
    return (
      !name.startsWith('BACKEND__') &&
      !name.startsWith('GOOGLE_') &&
      !name.startsWith('CONNECTIONSTRINGS__') &&
      !backendOnly.has(name)
    );
  }),
);
const backendEnv = { ...process.env };
for (const key of ['COINHUNTER_BUILD_ROOT', 'DOTENV_CONFIG_PATH']) {
  if (backendEnv[key]) backendEnv[key] = resolve(backendEnv[key]);
}

const services = [
  {
    name: 'BE',
    option: '--be',
    directory: './backend/',
    args: ['scripts/backend.js', 'start'],
    env: backendEnv,
  },
  {
    name: 'FE',
    option: '--fe',
    directory: './frontend/',
    args: ['server/start.js'],
    env: frontendEnv,
  },
]
  .filter((service) => !mode || service.option === mode)
  .map(({ name, directory, args, env }) => ({
    name,
    child: spawn(process.execPath, args, {
      cwd: fileURLToPath(new URL(directory, import.meta.url)),
      env: { ...env, COINHUNTER_STDIN_CONTROL: 'true' },
      windowsHide: true,
      stdio: ['pipe', 'inherit', 'inherit'],
    }),
  }));

const control =
  process.env.COINHUNTER_STDIN_CONTROL === 'true'
    ? createInterface({ input: process.stdin })
    : null;
let stopping = false;
let deadline;

function stop() {
  if (stopping) return;
  stopping = true;
  control?.close();
  for (const { child } of services) {
    if (child.exitCode === null && child.signalCode === null) child.stdin.end('shutdown\n');
  }
  deadline = setTimeout(() => {
    for (const { child } of services) {
      if (child.exitCode === null && child.signalCode === null) child.kill();
    }
    console.error('FE 또는 BE가 제한 시간 안에 종료되지 않았습니다.');
    process.exitCode = 1;
  }, 45000);
}

for (const signal of ['SIGINT', 'SIGTERM']) process.once(signal, stop);
control?.on('line', (line) => {
  if (line === 'shutdown') stop();
});
control?.on('close', stop);

await Promise.all(
  services.map(
    ({ name, child }) =>
      new Promise((done) => {
        child.stdin.on('error', () => {});
        child.once('error', (error) => {
          console.error(`${name} 실행 실패 (${error.code || error.name})`);
          process.exitCode = 1;
          stop();
        });
        child.once('close', (code, signal) => {
          if (!stopping) {
            console.error(`${name} 프로세스가 종료됐습니다 (${signal || code}).`);
            process.exitCode = code || 1;
            stop();
          }
          done();
        });
      }),
  ),
);
clearTimeout(deadline);
