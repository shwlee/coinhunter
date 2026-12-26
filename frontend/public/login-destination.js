const pages = new Set([
  '/',
  '/editor',
  '/game',
  '/admin',
  '/admin/maps',
  '/admin/maps/editor',
  '/events',
  '/admin/tournaments',
]);
const eventPage =
  /^\/(?:events\/[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}(?:\/games\/[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12})?|admin\/tournaments\/[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}(?:\/maps\/editor)?)$/i;
const mapIdPattern = /^[a-z0-9][a-z0-9-]{0,63}$/;

export function loginDestination(requested = '') {
  const separator = requested.indexOf('?');
  const path = separator < 0 ? requested : requested.slice(0, separator);
  if (!pages.has(path) && !eventPage.test(path)) return '/';
  if (separator < 0 || !path.endsWith('/maps/editor')) return path;
  const ids = new URLSearchParams(requested.slice(separator)).getAll('mapId');
  return ids.length === 1 && mapIdPattern.test(ids[0]) ? `${path}?mapId=${ids[0]}` : path;
}
