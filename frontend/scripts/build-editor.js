import { fileURLToPath } from 'node:url';
import { resolve } from 'node:path';
const root = fileURLToPath(new URL('../', import.meta.url));
export async function buildEditor() {
  const { build } = await import('esbuild');
  await build({
    absWorkingDir: root,
    entryPoints: ['src/code-editor.js'],
    bundle: true,
    format: 'esm',
    outfile: 'public/generated/code-editor.js',
    minify: true,
    legalComments: 'eof',
    target: ['es2020'],
  });
}
if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url))
  await buildEditor();
