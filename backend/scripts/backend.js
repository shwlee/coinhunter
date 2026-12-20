import './environment.js';
import { spawn } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';
import { resolve } from 'node:path';
import http from 'node:http';
import {
  assertBackendBuilt,
  buildBackend,
  buildConfiguration,
  runDotnet,
  serviceAssembly,
  serviceEnvironment,
} from './backend-tools.js';

const backend = fileURLToPath(new URL('../', import.meta.url));
export async function startBackend() {
  await assertBackendBuilt();
  const internalKey = process.env.COINHUNTER_INTERNAL_KEY || randomBytes(32).toString('base64url');
  const operationsUrl = process.env.COINHUNTER_OPERATIONS_URL || 'http://127.0.0.1:3101';
  const executionUrl = process.env.COINHUNTER_EXECUTION_URL || 'http://127.0.0.1:3102';
  const publicUrl =
    process.env.COINHUNTER_PUBLIC_URL ||
    (process.env.AUTH_MODE === 'google' && process.env.GOOGLE_REDIRECT_URI
      ? new URL(process.env.GOOGLE_REDIRECT_URI).origin
      : `http://127.0.0.1:${process.env.PORT || 3000}`);
  const environment =
    process.env.DOTNET_ENVIRONMENT || process.env.ASPNETCORE_ENVIRONMENT || 'Development';
  const hostEnvironment = serviceEnvironment();
  const executionEnvironment = Object.fromEntries(
    Object.entries(hostEnvironment).filter(
      ([key]) => !key.startsWith('Backend__TrustedProxies') && key !== 'Backend__OperationsStore',
    ),
  );
  const children = [];
  let closing = false;
  const stop = async () => {
    if (closing) return;
    closing = true;
    for (const { child, exited } of [...children].reverse()) {
      if (child.exitCode !== null || child.signalCode !== null) continue;
      child.stdin.end('shutdown\n');
      const timer = setTimeout(() => child.kill(), 20000);
      try {
        await exited;
      } finally {
        clearTimeout(timer);
      }
    }
  };
  for (const signal of ['SIGINT', 'SIGTERM'])
    process.once(signal, () => {
      void stop();
    });
  for (const name of ['CoinHunter.Execution.Host', 'CoinHunter.Operations.Api']) {
    const operations = name === 'CoinHunter.Operations.Api';
    const authentication = operations
      ? Object.fromEntries(
          Object.entries(process.env).filter(
            ([key]) =>
              ['AUTH_MODE', 'MOCK_COMPANY_DOMAIN'].includes(key) || key.startsWith('GOOGLE_'),
          ),
        )
      : {};
    const child = spawn('dotnet', [serviceAssembly(name)], {
      cwd: backend,
      env: serviceEnvironment(
        {
          ASPNETCORE_ENVIRONMENT: environment,
          DOTNET_ENVIRONMENT: environment,
          COINHUNTER_INTERNAL_KEY: internalKey,
          Backend__ListenUrl: operations ? operationsUrl : executionUrl,
          Backend__ExecutionUrl: executionUrl,
          Backend__PublicUrl: publicUrl,
          Backend__UseStdinControl: 'true',
          Backend__Root: process.env.Backend__Root || backend,
          ...(operations
            ? {
                Backend__TrustedProxies__0: process.env.Backend__TrustedProxies__0 || '127.0.0.1',
                ConnectionStrings__Operations: process.env.ConnectionStrings__Operations,
              }
            : {
                ConnectionStrings__Games: process.env.ConnectionStrings__Games,
                Backend__CSharpValidation__HostAssembly:
                  process.env.Backend__CSharpValidation__HostAssembly ||
                  serviceAssembly('CoinHunter.CSharp.Host'),
              }),
          ...authentication,
        },
        operations ? hostEnvironment : executionEnvironment,
      ),
      windowsHide: true,
      stdio: ['pipe', 'inherit', 'inherit'],
    });
    const exited = new Promise((resolveExit) => {
      child.once('error', () => resolveExit(1));
      child.once('exit', resolveExit);
    });
    child.stdin.on('error', () => {});
    children.push({ child, exited });
    void exited.then((code) => {
      if (!closing) {
        process.exitCode = code || 1;
        void stop();
      }
    });
  }
  try {
    const readyBy = Date.now() + 10000;
    while (true) {
      if (
        closing ||
        children.some(({ child }) => child.exitCode !== null || child.signalCode !== null)
      )
        throw new Error('Backend host exited before readiness.');
      const ready = await new Promise((resolveReady) => {
        const probe = http.get(
          new URL('/health/ready', operationsUrl),
          { timeout: 1500 },
          (response) => {
            response.resume();
            resolveReady(response.statusCode === 200);
          },
        );
        probe.on('timeout', () => probe.destroy());
        probe.on('error', () => resolveReady(false));
      });
      if (ready) break;
      if (Date.now() >= readyBy) throw new Error('Backend readiness timed out.');
      await new Promise((resolveWait) => setTimeout(resolveWait, 100));
    }
  } catch (error) {
    await stop();
    throw error;
  }
  const control =
    process.env.COINHUNTER_STDIN_CONTROL === 'true'
      ? createInterface({ input: process.stdin })
      : null;
  control?.on('line', (line) => {
    if (line === 'shutdown') void stop();
  });
  control?.on('close', () => {
    void stop();
  });
  console.log(`Coin Hunter backend ready at ${operationsUrl}`);
  await Promise.all(children.map((item) => item.exited));
  control?.close();
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try {
    const command = process.argv[2];
    if (command === 'build') await buildBackend();
    else if (command === 'start') await startBackend();
    else if (command === 'dev') {
      await buildBackend();
      await startBackend();
    } else if (command === 'test') {
      await buildBackend();
      await runDotnet([
        'run',
        '--project',
        'tests/CoinHunter.Backend.Checks',
        '--no-build',
        '--configuration',
        buildConfiguration,
        '--no-launch-profile',
        '--',
        backend,
      ]);
    } else throw new Error('Use: node scripts/backend.js build|start|dev|test');
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
