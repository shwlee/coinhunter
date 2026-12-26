import { loginDestination } from './login-destination.js';

export async function api(path, options = {}) {
  const response = await fetch(path, {
    ...options,
    headers: { 'Content-Type': 'application/json', ...options.headers },
  });
  if (response.status === 401 || (response.status === 403 && path.startsWith('/api/admin/')))
    redirectAdminAccess(response.status);
  const data = await response.json();
  if (!response.ok)
    throw Object.assign(new Error(data.error || '요청에 실패했습니다.'), {
      diagnostic: data.diagnostic,
      code: data.code,
      status: response.status,
    });
  return data;
}

function adminErrorPath(status, path) {
  return status === 401 ? `/errors/401?next=${encodeURIComponent(path)}` : '/errors/403';
}

export function redirectAdminAccess(status) {
  const path = location.pathname;
  if ((path !== '/admin' && !path.startsWith('/admin/')) || (status !== 401 && status !== 403))
    return false;
  if (!document.body.hidden) {
    document.body.hidden = true;
    location.replace(adminErrorPath(status, loginDestination(path + location.search)));
  }
  return true;
}

export function requireAdminSession(session) {
  if (session.user?.role !== 'admin') {
    redirectAdminAccess(session.user ? 403 : 401);
    return false;
  }
  watchAdminSession();
  return true;
}

function watchAdminSession() {
  const status = document.createElement('p');
  status.className = 'admin-session-status';
  status.setAttribute('role', 'status');
  status.hidden = true;
  document.body.append(status);
  let timer;
  let request;

  function conceal(message = '관리자 권한을 확인하고 있습니다.') {
    document.body.dataset.adminSessionPending = '';
    status.textContent = message;
    status.hidden = false;
  }

  async function check() {
    if (document.hidden || document.body.hidden || request) return;
    clearTimeout(timer);
    const controller = new AbortController();
    request = controller;
    const deadline = setTimeout(() => controller.abort(), 5000);
    try {
      const { user } = await api('/api/session', { cache: 'no-store', signal: controller.signal });
      if (request !== controller || document.body.hidden) return;
      if (user?.role !== 'admin') redirectAdminAccess(user ? 403 : 401);
      else {
        status.hidden = true;
        delete document.body.dataset.adminSessionPending;
      }
    } catch {
      if (request === controller && !document.body.hidden)
        conceal('서버에 연결하는 중입니다. 연결이 복구되면 관리자 권한을 다시 확인합니다.');
    } finally {
      clearTimeout(deadline);
      if (request === controller) {
        request = undefined;
        if (!document.hidden && !document.body.hidden) timer = setTimeout(check, 5000);
      }
    }
  }

  function suspend() {
    clearTimeout(timer);
    request?.abort();
    request = undefined;
    conceal();
  }

  document.addEventListener('visibilitychange', () => {
    if (document.hidden) suspend();
    else void check();
  });
  window.addEventListener('pagehide', suspend);
  window.addEventListener('pageshow', (event) => {
    if (event.persisted) void check();
  });
  window.addEventListener('focus', () => {
    if (!document.hidden && !document.body.hidden) {
      conceal();
      void check();
    }
  });
  if (document.hidden) suspend();
  else timer = setTimeout(check, 5000);
}

export function configureAdminLink(link, user) {
  link.hidden = user?.role !== 'admin';
  if (link.hidden) return;
  let checking = false;
  link.onclick = async (event) => {
    if (event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey)
      return;
    event.preventDefault();
    if (checking) return;
    checking = true;
    try {
      const current = await api('/api/session');
      if (current.user?.role === 'admin') location.assign(link.href);
      else {
        link.hidden = true;
        const status = current.user ? 403 : 401;
        if (!redirectAdminAccess(status)) location.assign(adminErrorPath(status, '/admin'));
      }
    } catch {
      link.hidden = true;
    } finally {
      checking = false;
    }
  };
}

export function writeAlgorithm({ id, revision, name, language, source }) {
  const query = new URLSearchParams({ name, language });
  if (id) query.set('revision', String(revision));
  return api(`${id ? `/api/algorithms/${id}` : '/api/algorithms'}?${query}`, {
    method: id ? 'PUT' : 'POST',
    headers: { 'Content-Type': 'text/plain; charset=utf-8' },
    body: source,
  });
}

export async function loadAccountList(path, key, { cursor = false } = {}) {
  const items = new Map();
  const seenCursors = new Set();
  const query = new URLSearchParams({ limit: '100' });
  let offset = 0;
  while (true) {
    if (!cursor) query.set('offset', String(offset));
    const page = await api(`${path}?${query}`);
    for (const item of page[key]) items.set(item.id, item);
    if (cursor) {
      if (page.nextCursor == null) return [...items.values()];
      if (
        typeof page.nextCursor !== 'string' ||
        !page.nextCursor ||
        seenCursors.has(page.nextCursor)
      )
        throw new Error('목록의 다음 페이지를 불러올 수 없습니다.');
      seenCursors.add(page.nextCursor);
      query.set('cursor', page.nextCursor);
    } else {
      if (page.nextOffset == null) return [...items.values()];
      if (!Number.isSafeInteger(page.nextOffset) || page.nextOffset <= offset)
        throw new Error('목록의 다음 페이지를 불러올 수 없습니다.');
      offset = page.nextOffset;
    }
  }
}

export async function accountBar(onChange = () => {}) {
  const host = document.getElementById('account-bar');
  const session = await api('/api/session');
  host.replaceChildren();
  const label = document.createElement('span');
  label.textContent = session.user ? session.user.email : '게스트';
  host.append(label);
  if (session.user) {
    if (session.user.role === 'admin' && location.pathname !== '/admin') {
      const admin = document.createElement('a');
      admin.className = 'admin-link';
      admin.href = '/admin';
      admin.textContent = '관리자 페이지';
      configureAdminLink(admin, session.user);
      host.append(admin);
    }
    const logout = document.createElement('button');
    logout.textContent = '로그아웃';
    logout.type = 'button';
    logout.onclick = async () => {
      if (!confirm('로그아웃하면 실행 중인 테스트가 종료됩니다. 계속할까요?')) return;
      try {
        await api('/api/auth/logout', { method: 'POST', body: '{}' });
        location.assign('/signin');
      } catch (error) {
        alert(error.message);
      }
    };
    host.append(logout);
  } else {
    const login = document.createElement('a');
    login.textContent = '로그인 / 가입';
    const next = ['/editor', '/game'].includes(location.pathname) ? location.pathname : '/';
    login.href = `/signin?next=${encodeURIComponent(next)}`;
    host.append(login);
  }
  onChange(session);
  return session;
}
