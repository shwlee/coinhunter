import 'dotenv/config';
import { fileURLToPath } from 'node:url';
import { resolve } from 'node:path';

export async function buildProject() {
  const { buildEditor } = await import('../../frontend/scripts/build-editor.js');
  const { buildBackend } = await import('./backend-tools.js');
  await buildEditor();
  await buildBackend();
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try {
    await buildProject();
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
