import { fileURLToPath } from 'node:url';
import { buildBackendContent } from '../../backend/scripts/backend-content.js';

export { buildBackendContent };
if (process.argv[1] === fileURLToPath(import.meta.url)) await buildBackendContent();
