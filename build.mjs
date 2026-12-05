import { spawnSync } from 'node:child_process';
import { resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const npm = process.env.npm_execpath;
if (!npm) throw new Error('Run npm run build from the repository root.');

const env = { ...process.env };
for (const key of ['COINHUNTER_BUILD_ROOT', 'DOTENV_CONFIG_PATH']) {
  if (env[key]) env[key] = resolve(env[key]);
}

for (const directory of ['./frontend/', './backend/']) {
  const result = spawnSync(process.execPath, [npm, 'run', 'build'], {
    cwd: fileURLToPath(new URL(directory, import.meta.url)),
    env,
    stdio: 'inherit',
    windowsHide: true,
  });
  if (result.error) throw result.error;
  if (result.status !== 0) {
    process.exitCode = result.status ?? 1;
    break;
  }
}
