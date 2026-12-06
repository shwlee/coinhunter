export async function api(path, options = {}) {
  const response = await fetch(path, {
    ...options,
    headers: { 'Content-Type': 'application/json', ...options.headers },
  });
  const data = await response.json();
  if (!response.ok)
    throw Object.assign(new Error(data.error || '요청에 실패했습니다.'), {
      diagnostic: data.diagnostic,
      code: data.code,
      status: response.status,
    });
  return data;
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
