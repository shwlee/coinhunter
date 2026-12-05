import './environment.js';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { assertBackendBuilt, serviceAssembly, serviceEnvironment } from './backend-tools.js';
const root = fileURLToPath(new URL('../', import.meta.url));
try {
  await assertBackendBuilt({ services: ['CoinHunter.Operations.Api'] });
  const child = spawn(
    'dotnet',
    [serviceAssembly('CoinHunter.Operations.Api'), 'maintenance', ...process.argv.slice(2)],
    {
      cwd: root,
      windowsHide: true,
      stdio: 'inherit',
      env: serviceEnvironment({
        Backend__Root: process.env.Backend__Root || root,
        DOTNET_ENVIRONMENT:
          process.env.DOTNET_ENVIRONMENT || process.env.ASPNETCORE_ENVIRONMENT || 'Development',
        ConnectionStrings__Operations: process.env.ConnectionStrings__Operations,
      }),
    },
  );
  process.exitCode = await new Promise((resolveExit, reject) => {
    child.once('error', reject);
    child.once('exit', (code) => resolveExit(code ?? 1));
  });
} catch (error) {
  console.error(
    'Maintenance failed. Verify arguments and stop Operations before changing its files.',
  );
  console.error(error.message);
  process.exitCode = 1;
}
