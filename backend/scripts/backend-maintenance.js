import './environment.js';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { assertBackendBuilt, serviceAssembly, serviceEnvironment } from './backend-tools.js';
const root = fileURLToPath(new URL('../', import.meta.url));
try {
  const gameCommand = ['games-status', 'migrate-games', 'import-games'].includes(process.argv[2]);
  const service = gameCommand ? 'CoinHunter.Execution.Host' : 'CoinHunter.Operations.Api';
  await assertBackendBuilt({ services: [service] });
  const child = spawn(
    'dotnet',
    [serviceAssembly(service), 'maintenance', ...process.argv.slice(2)],
    {
      cwd: root,
      windowsHide: true,
      stdio: 'inherit',
      env: serviceEnvironment({
        Backend__Root: process.env.Backend__Root || root,
        DOTNET_ENVIRONMENT:
          process.env.DOTNET_ENVIRONMENT || process.env.ASPNETCORE_ENVIRONMENT || 'Development',
        ...(gameCommand
          ? { ConnectionStrings__Games: process.env.ConnectionStrings__Games }
          : { ConnectionStrings__Operations: process.env.ConnectionStrings__Operations }),
      }),
    },
  );
  process.exitCode = await new Promise((resolveExit, reject) => {
    child.once('error', reject);
    child.once('exit', (code) => resolveExit(code ?? 1));
  });
} catch (error) {
  console.error(
    'Maintenance failed. Verify arguments and stop the corresponding service before changing its files.',
  );
  console.error(error.message);
  process.exitCode = 1;
}
