import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import { join } from 'node:path';
import { tmpdir } from 'node:os';
import { FileAccountRepository } from '../../backend/node/src/persistence/file-account-repository.js';
import { createAuthoring } from '../../backend/node/src/authoring-api.js';
import { createGameServer } from '../scripts/legacy-server.js';

test('production refuses explicit mock authentication', () => {
  const original = process.env.NODE_ENV;
  try {
    process.env.NODE_ENV = 'production';
    assert.throws(() => createAuthoring({ mock: true }), /목업 인증/);
  } finally {
    if (original === undefined) delete process.env.NODE_ENV;
    else process.env.NODE_ENV = original;
  }
});

test('local accounts persist, isolate code, reject conflicts and revoke disabled users', async (t) => {
  const dir = await mkdtemp(join(tmpdir(), 'coinhunter-auth-'));
  const fileAccounts = new FileAccountRepository(join(dir, 'store.json'));
  await fileAccounts.bootstrapAdmin('admin@company.test');
  const accounts = {};
  for (const method of [
    'login',
    'user',
    'listUsers',
    'updateUser',
    'list',
    'get',
    'metadata',
    'sourcePath',
    'openSource',
    'snapshotSource',
    'save',
    'softDelete',
    'history',
    'historyEntry',
    'historySourcePath',
    'recordMatch',
  ])
    accounts[method] = fileAccounts[method].bind(fileAccounts);
  const { server, close } = createGameServer({ authoring: createAuthoring({ accounts }) });
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  t.after(async () => {
    await close();
    await rm(dir, { recursive: true, force: true });
  });
  const base = `http://127.0.0.1:${server.address().port}`;
  const call = (path, method = 'GET', data, cookie = '') =>
    fetch(base + path, {
      method,
      headers: { 'Content-Type': 'application/json', cookie },
      ...(data !== undefined ? { body: JSON.stringify(data) } : {}),
    });
  const login = async (email) => {
    const response = await call('/api/auth/mock', 'POST', { email });
    assert.equal(response.status, 200);
    return {
      cookie: response.headers.get('set-cookie').split(';')[0],
      user: (await response.json()).user,
    };
  };
  assert.equal((await call('/api/algorithms')).status, 401);
  const entryPage = await fetch(base + '/', { redirect: 'manual' });
  assert.equal(entryPage.status, 302);
  assert.equal(entryPage.headers.get('location'), '/signin');
  assert.equal((await call('/signin')).status, 200);
  const protectedPage = await fetch(base + '/editor', { redirect: 'manual' });
  assert.equal(protectedPage.status, 302);
  assert.equal(protectedPage.headers.get('location'), '/signin?next=%2Feditor');
  const adminRedirect = await fetch(base + '/admin', { redirect: 'manual' });
  assert.equal(adminRedirect.status, 302);
  assert.equal(adminRedirect.headers.get('location'), '/signin?next=%2Fadmin');
  assert.equal((await call('/api/admin/users')).status, 401);
  assert.equal((await call('/api/auth/mock', 'POST', { email: 'anyone@gmail.com' })).status, 403);
  const admin = await login('admin@company.test');
  assert.equal((await call('/', 'GET', undefined, admin.cookie)).status, 200);
  const adminPage = await call('/admin', 'GET', undefined, admin.cookie);
  assert.equal(adminPage.status, 200);
  assert.match(await adminPage.text(), /관리자 페이지/);
  const a = await login('developer@company.test');
  const b = await login('tester@company.test');
  assert.equal(admin.user.role, 'admin');
  const deniedPage = await call('/admin', 'GET', undefined, a.cookie);
  assert.equal(deniedPage.status, 403);
  assert.match(await deniedPage.text(), /관리자만 접근/);
  assert.equal((await call('/api/admin/maps', 'POST', {}, a.cookie)).status, 403);
  const source =
    'module.exports = class { initialize() {} getName() { return "saved"; } moveNext() { return -1; } }';
  const created = await call('/api/algorithms', 'POST', { name: 'first', source }, a.cookie);
  assert.equal(created.status, 201);
  const item = await created.json();
  assert.equal((await call(`/api/algorithms/${item.id}`, 'GET', undefined, b.cookie)).status, 404);
  assert.equal(
    (
      await call(
        `/api/algorithms/${item.id}`,
        'PUT',
        { name: 'hack', source, revision: 1 },
        b.cookie,
      )
    ).status,
    404,
  );
  const updates = await Promise.all(
    [1, 2].map((n) =>
      call(
        `/api/algorithms/${item.id}`,
        'PUT',
        { name: `save${n}`, source, revision: 1 },
        a.cookie,
      ),
    ),
  );
  assert.deepEqual(updates.map((r) => r.status).sort(), [200, 409]);
  assert.equal(
    (await new FileAccountRepository(join(dir, 'store.json')).get(a.user.id, item.id)).revision,
    2,
  );
  const secondLogin = await login(a.user.email);
  assert.equal(
    (await (await call('/api/algorithms', 'GET', undefined, secondLogin.cookie)).json()).algorithms
      .length,
    1,
  );
  const maps = (await (await call('/api/maps')).json()).maps;
  const input = {
    algorithmId: item.id,
    mapId: maps[0].id,
    dummyCount: 0,
    blackMatter: false,
    destroyWalls: false,
  };
  assert.equal((await call('/api/matches', 'POST', input, b.cookie)).status, 404);
  const matchResponse = await call('/api/matches', 'POST', input, a.cookie);
  assert.equal(matchResponse.status, 201);
  const match = await matchResponse.json();
  assert.equal((await call('/api/matches', 'POST', input, secondLogin.cookie)).status, 409);
  const path = `/api/algorithms/${item.id}`;
  const deleteCode = (cookie, query = '?revision=2') =>
    call(path + query, 'DELETE', undefined, cookie);
  assert.equal((await deleteCode('')).status, 401);
  assert.equal((await deleteCode(admin.cookie)).status, 404);
  assert.equal((await deleteCode(b.cookie)).status, 404);
  assert.equal((await deleteCode(a.cookie, '?revision=2&revision=2')).status, 400);
  assert.equal((await deleteCode(a.cookie, '?revision=1')).status, 409);
  const original = await fileAccounts.sourcePath(a.user.id, item.id);
  assert.equal((await deleteCode(a.cookie)).status, 200);
  const deleted = (await fileAccounts.read()).algorithms.find((row) => row.id === item.id);
  assert.ok(deleted.deletedAt);
  assert.equal((await deleteCode(a.cookie)).status, 200);
  assert.equal(
    (await fileAccounts.read()).algorithms.find((row) => row.id === item.id).deletedAt,
    deleted.deletedAt,
  );
  assert.deepEqual(
    (await (await call('/api/algorithms', 'GET', undefined, a.cookie)).json()).algorithms,
    [],
  );
  for (const suffix of ['', '/source', '?metadata=1'])
    assert.equal((await call(path + suffix, 'GET', undefined, a.cookie)).status, 404);
  assert.equal(
    (await call(path, 'PUT', { name: 'restore', source, revision: 2 }, a.cookie)).status,
    404,
  );
  await assert.rejects(
    fileAccounts.snapshotSource(a.user.id, item.id, join(dir, 'deleted.js'), 2),
    {
      status: 404,
    },
  );
  assert.equal(await readFile(original, 'utf8'), source);
  assert.equal((await call('/api/admin/users', 'GET', undefined, a.cookie)).status, 403);
  const google = await fileAccounts.loginIdentity(
    { provider: 'google', subject: 'private-admin-sub', email: admin.user.email },
    { allowCreate: true },
  );
  const adminUsers = (await (await call('/api/admin/users', 'GET', undefined, admin.cookie)).json())
    .users;
  assert.deepEqual(adminUsers.find((user) => user.id === google.id).authProviders, ['google']);
  assert.deepEqual(adminUsers.find((user) => user.id === admin.user.id).authProviders, ['mock']);
  assert.equal(JSON.stringify(adminUsers).includes('private-admin-sub'), false);
  assert.equal(
    (
      await call(
        `/api/admin/users/${b.user.id}`,
        'PUT',
        { active: true, role: 'admin' },
        admin.cookie,
      )
    ).status,
    200,
  );
  assert.equal(
    (
      await call(
        `/api/admin/users/${admin.user.id}`,
        'PUT',
        { active: true, role: 'user' },
        admin.cookie,
      )
    ).status,
    409,
  );
  assert.equal((await call('/api/admin/users', 'GET', undefined, b.cookie)).status, 200);
  await call(`/api/admin/users/${b.user.id}`, 'PUT', { active: true, role: 'user' }, admin.cookie);
  assert.equal((await call('/api/admin/users', 'GET', undefined, b.cookie)).status, 403);
  assert.equal(
    (
      await call(
        `/api/admin/users/${admin.user.id}`,
        'PUT',
        { active: false, role: 'admin' },
        admin.cookie,
      )
    ).status,
    409,
  );
  assert.equal(
    (
      await call(
        `/api/admin/users/${a.user.id}`,
        'PUT',
        { active: false, role: 'user' },
        admin.cookie,
      )
    ).status,
    200,
  );
  assert.equal((await call('/api/algorithms', 'GET', undefined, a.cookie)).status, 401);
  assert.equal((await call('/api/algorithms', 'GET', undefined, secondLogin.cookie)).status, 401);
  assert.equal((await call(`/api/matches/${match.id}`, 'GET', undefined, a.cookie)).status, 404);
  assert.equal((await call('/api/auth/mock', 'POST', { email: a.user.email })).status, 403);
  await call(`/api/admin/users/${a.user.id}`, 'PUT', { active: true, role: 'user' }, admin.cookie);
  const fresh = await login(a.user.email);
  assert.equal((await call('/api/algorithms', 'GET', undefined, fresh.cookie)).status, 200);
  const largeSource = `${source}\n/*${'x'.repeat(1_000_000)}*/`;
  assert.equal(
    (await call('/api/algorithms', 'POST', { name: 'large', source: largeSource }, fresh.cookie))
      .status,
    201,
  );
  await call('/api/auth/logout', 'POST', {}, fresh.cookie);
  assert.equal((await call('/api/algorithms', 'GET', undefined, fresh.cookie)).status, 401);
});

test('mock disabled mode exposes no mock identities and rejects mock login', async (t) => {
  const { server, close } = createGameServer({ authoring: createAuthoring({ mock: false }) });
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  t.after(close);
  const base = `http://127.0.0.1:${server.address().port}`;
  assert.deepEqual((await (await fetch(base + '/api/session')).json()).identities, []);
  assert.equal(
    (
      await fetch(base + '/api/auth/mock', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: '{}',
      })
    ).status,
    403,
  );
});
