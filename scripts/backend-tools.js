import { spawn } from 'node:child_process';
import { mkdir, stat } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import { resolve } from 'node:path';

const root = fileURLToPath(new URL('../', import.meta.url));
const backend = resolve(root, 'backend');
export const buildConfiguration = process.env.COINHUNTER_BUILD_CONFIGURATION || 'Debug';
if (!['Debug', 'Release'].includes(buildConfiguration))
  throw new Error('COINHUNTER_BUILD_CONFIGURATION must be Debug or Release.');
// Optional isolated build for testing while the normal development server holds its DLLs.
const buildRoot = process.env.COINHUNTER_BUILD_ROOT
  ? resolve(root, process.env.COINHUNTER_BUILD_ROOT)
  : null;
export const dotnetEnvironment = {
  ...process.env,
  DOTNET_CLI_HOME: resolve(root, 'artifacts/dotnet-home'),
  DOTNET_CLI_TELEMETRY_OPTOUT: '1',
  DOTNET_SKIP_FIRST_TIME_EXPERIENCE: '1',
  DOTNET_GENERATE_ASPNET_CERTIFICATE: 'false',
  DOTNET_ADD_GLOBAL_TOOLS_TO_PATH: 'false',
  DOTNET_NOLOGO: '1',
  ...(buildRoot ? { ArtifactsPath: buildRoot } : {}),
};

export function serviceEnvironment(overrides = {}, base = dotnetEnvironment) {
  const allowed = new Set([
    'path',
    'pathext',
    'systemroot',
    'windir',
    'comspec',
    'temp',
    'tmp',
    'home',
    'userprofile',
    'appdata',
    'localappdata',
    'programfiles',
    'programfiles(x86)',
    'programw6432',
    'dotnet_root',
    'dotnet_root_x64',
    'dotnet_root(x86)',
    'dotnet_cli_home',
    'dotnet_cli_telemetry_optout',
    'dotnet_skip_first_time_experience',
    'dotnet_generate_aspnet_certificate',
    'dotnet_add_global_tools_to_path',
    'dotnet_nologo',
    'aspnetcore_environment',
    'dotnet_environment',
    'aspnetcore_forwardedheaders_enabled',
    'coinhunter_internal_key',
  ]);
  return Object.fromEntries(
    Object.entries({ ...base, ...overrides }).filter(
      ([key, value]) =>
        value !== undefined &&
        (allowed.has(key.toLowerCase()) ||
          key.startsWith('Backend__') ||
          (Object.hasOwn(overrides, key) &&
            (['AUTH_MODE', 'MOCK_COMPANY_DOMAIN'].includes(key) || key.startsWith('GOOGLE_')))),
    ),
  );
}

export function runDotnet(args, { quiet = false } = {}) {
  return new Promise((resolveRun, reject) => {
    const child = spawn('dotnet', args, {
      cwd: backend,
      env: dotnetEnvironment,
      windowsHide: true,
      stdio: quiet ? ['ignore', 'pipe', 'pipe'] : 'inherit',
    });
    let output = '';
    if (quiet)
      for (const stream of [child.stdout, child.stderr])
        stream.on('data', (chunk) => {
          output = (output + chunk).slice(-24000);
        });
    child.once('error', reject);
    child.once('exit', (code) =>
      code === 0
        ? resolveRun(output)
        : reject(new Error(`dotnet command failed (${code})${quiet ? ': ' + output : ''}`)),
    );
  });
}

export async function buildBackend() {
  const { buildBackendContent } = await import('./backend-content.js');
  await buildBackendContent();
  const feed = resolve(root, 'artifacts/nuget-empty-feed');
  await mkdir(feed, { recursive: true });
  // Stage 1 needs only SDK/shared frameworks: restore without contacting external feeds.
  await runDotnet(['restore', 'CoinHunter.sln', '--source', feed, '--ignore-failed-sources']);
  await runDotnet([
    'build',
    'CoinHunter.sln',
    '--no-restore',
    '--configuration',
    buildConfiguration,
  ]);
}

export function serviceAssembly(name) {
  if (buildRoot)
    return resolve(buildRoot, 'bin', name, buildConfiguration.toLowerCase(), `${name}.dll`);
  const directory = name === 'CoinHunter.Backend.Checks' ? 'tests' : 'src';
  return resolve(backend, directory, name, `bin/${buildConfiguration}/net10.0`, `${name}.dll`);
}

export async function assertBackendBuilt({
  frontend = false,
  services = ['CoinHunter.Execution.Host', 'CoinHunter.Operations.Api', 'CoinHunter.CSharp.Host'],
} = {}) {
  const files = services.flatMap((name) => {
    const assembly =
      name === 'CoinHunter.CSharp.Host' && process.env.Backend__CSharpValidation__HostAssembly
        ? process.env.Backend__CSharpValidation__HostAssembly
        : serviceAssembly(name);
    return [
      assembly,
      assembly.replace(/\.dll$/, '.deps.json'),
      assembly.replace(/\.dll$/, '.runtimeconfig.json'),
    ];
  });
  files.push(
    resolve(backend, 'contracts/generated/game-content.json'),
    resolve(backend, 'contracts/generated/algorithm-preflight.json'),
  );
  if (frontend) files.push(resolve(root, 'frontend/public/generated/code-editor.js'));
  const missing = (
    await Promise.all(
      files.map(async (file) => {
        try {
          return (await stat(file)).isFile() ? null : file;
        } catch (error) {
          if (['ENOENT', 'ENOTDIR'].includes(error.code)) return file;
          throw error;
        }
      }),
    )
  ).filter(Boolean);
  if (missing.length)
    throw new Error(
      `빌드 결과가 없습니다 (${buildConfiguration}). 먼저 ${frontend ? 'npm run build 또는 npm run dev' : 'npm run backend:build 또는 npm run backend:dev'}를 실행하세요.\n${missing.join('\n')}`,
    );
}
