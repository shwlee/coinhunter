import { copyFile, readFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';

const workspace = new URL('../../', import.meta.url);
const shared = [
  'algorithm-strategy.js',
  'characters.js',
  'map-array.js',
  'map-editing.js',
  'strategy-templates.js',
];
const rules = [
  'algorithm-api.md',
  'algorithm-authoring-rules.md',
  'algorithm-authoring-rules-csharp.md',
  'game-rules.md',
];

export async function syncShared({ check = false } = {}) {
  const copies = [
    ...shared.map((name) => [`shared/${name}`, `frontend/public/shared/${name}`]),
    ...shared.map((name) => [`shared/${name}`, `backend/shared/${name}`]),
    ...rules.map((name) => [`docs/${name}`, `backend/contracts/rules/${name}`]),
  ];
  for (const [source, target] of copies) {
    const from = new URL(source, workspace);
    const to = new URL(target, workspace);
    if (check) {
      const [left, right] = await Promise.all([readFile(from, 'utf8'), readFile(to, 'utf8')]);
      if (left.replaceAll('\r\n', '\n') !== right.replaceAll('\r\n', '\n'))
        throw new Error(`${target} is out of sync. Run npm --prefix integration run sync:shared.`);
    } else await copyFile(from, to);
  }
}

if (process.argv[1] === fileURLToPath(import.meta.url))
  await syncShared({ check: process.argv.includes('--check') });
