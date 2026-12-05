import { createGameServer as createLegacyServer } from '../../backend/node/src/server.js';
import { assets } from '../../frontend/server/asset-catalog.js';

export function createGameServer(options) {
  return createLegacyServer({
    ...options,
    frontend: { assets, directory: new URL('../../frontend/public/', import.meta.url) },
  });
}
