import { config } from 'dotenv';
import { readFile } from 'node:fs/promises';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';
import { createFrontendServer } from './frontend-server.js';

config({
  path: process.env.DOTENV_CONFIG_PATH || fileURLToPath(new URL('../.env', import.meta.url)),
});

async function start() {
  const editor = new URL('../public/generated/code-editor.js', import.meta.url);
  try {
    await readFile(editor);
  } catch (error) {
    if (error.code !== 'ENOENT') throw error;
    throw new Error('FE 빌드 결과가 없습니다. frontend 폴더에서 npm run build를 실행하세요.');
  }
  const port = Number(process.env.COINHUNTER_FE_PORT || 3000);
  if (!Number.isInteger(port) || port < 1 || port > 65535) throw new Error('Invalid FE port.');
  const publicUrl = process.env.COINHUNTER_PUBLIC_URL || `http://127.0.0.1:${port}`;
  const web = createFrontendServer({
    publicUrl,
    operationsUrl: process.env.COINHUNTER_OPERATIONS_URL || 'http://127.0.0.1:3101',
  });
  await new Promise((resolve, reject) => {
    web.server.once('error', reject);
    web.server.listen(port, process.env.COINHUNTER_FE_HOST || '127.0.0.1', resolve);
  });
  const control =
    process.env.COINHUNTER_STDIN_CONTROL === 'true'
      ? createInterface({ input: process.stdin })
      : null;
  let stopping = false;
  const stop = async () => {
    if (stopping) return;
    stopping = true;
    control?.close();
    await web.close();
  };
  process.once('SIGINT', stop);
  process.once('SIGTERM', stop);
  control?.on('line', (line) => {
    if (line === 'shutdown') void stop();
  });
  control?.on('close', stop);
  console.log(`Coin Hunter frontend ready at ${publicUrl}`);
}

try {
  await start();
} catch (error) {
  console.error(error.message);
  process.exitCode = 1;
}
