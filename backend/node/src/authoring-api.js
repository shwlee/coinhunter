import { stat, unlink } from 'node:fs/promises';
import { pipeline } from 'node:stream/promises';
import { createAccountRepository } from './persistence/account-repository.js';
import { fail } from './persistence/errors.js';
import { validateAlgorithm } from './runtime/preflight.js';
import { createMockProvider } from './auth/mock-provider.js';
import { createAuthenticationService } from './auth/authentication-service.js';
import { readAuthConfig } from './auth/config.js';
import { createGoogleProvider } from './auth/google-provider.js';
import { createMemorySessionStore } from './auth/memory-session-store.js';
import { loadAlgorithmContract } from './algorithm-assistant/contract.js';

export function createAuthoring({
  accounts = createAccountRepository(),
  authConfig = readAuthConfig(),
  mock = authConfig.mode === 'mock',
  domain = process.env.MOCK_COMPANY_DOMAIN || 'company.test',
  googleClient,
} = {}) {
  const google =
    authConfig.mode === 'google'
      ? createGoogleProvider({ config: authConfig, client: googleClient })
      : null;
  const sessions = createMemorySessionStore({
    secure: !!authConfig.secure,
    sameSite: google ? 'Lax' : 'Strict',
  });
  const authentication = createAuthenticationService({
    accounts,
    providers: [
      createMockProvider({ accounts, enabled: !google && mock, domain }),
      ...(google ? [google] : []),
    ],
    sessions,
    allowIdentitySignup: async () => !!google,
  });
  const { current, requireUser } = authentication;
  const saveQueues = new Map();
  async function checkAndSave(owner, id, input, sourcePath, signal) {
    const queue = saveQueues.get(owner) || { count: 0, tail: Promise.resolve() };
    if (queue.count >= 4) throw fail(429, '코드 저장이 대기 중입니다. 잠시 후 다시 시도하세요.');
    const previous = queue.tail;
    let release;
    queue.tail = new Promise((resolve) => (release = resolve));
    queue.count++;
    saveQueues.set(owner, queue);
    try {
      await previous;
      const checked = await validateAlgorithm(input.source, owner, sourcePath, signal);
      if (!checked.ok)
        return { status: 400, body: { ...checked, code: 'algorithm_validation_failed' } };
      if (signal.aborted) return null;
      const body = await accounts.save(owner, id, input, sourcePath, {
        state: 'passed',
        message: '저장됨 · 코드 검사 통과',
        checkedAt: new Date().toISOString(),
      });
      return { status: id ? 200 : 201, body };
    } finally {
      release();
      if (--queue.count === 0) saveQueues.delete(owner);
    }
  }
  return {
    accounts,
    current,
    requireUser,
    async close() {
      authentication.close();
    },
    async route(request, response, url, user, readJson, json, revoke, readSourceFile) {
      if (await authentication.route(request, response, url, user, readJson, json, revoke))
        return true;
      const path = url.pathname;
      if (path === '/api/ai' || path.startsWith('/api/ai/'))
        throw fail(410, '직접 AI 연결 기능은 제공하지 않습니다. 프롬프트 생성기를 이용하세요.');
      if (path === '/api/algorithm-assistant/contract') {
        requireUser(user);
        if (request.method !== 'GET') {
          response.setHeader('Allow', 'GET');
          throw fail(405, 'GET 요청만 사용할 수 있습니다.');
        }
        let contract;
        try {
          contract = await loadAlgorithmContract();
        } catch {
          throw fail(503, '알고리즘 규약을 불러오지 못했습니다. 잠시 후 다시 시도하세요.');
        }
        json(response, 200, contract);
        return true;
      }
      if (path.startsWith('/api/admin/')) {
        requireUser(user);
        if (user.role !== 'admin') throw fail(403, '관리자 권한이 필요합니다.');
        if (path === '/api/admin/users' && request.method === 'GET') {
          json(response, 200, { users: await accounts.listUsers() });
          return true;
        }
        const id = path.match(/^\/api\/admin\/users\/([a-f0-9-]+)$/)?.[1];
        if (id && request.method === 'PUT') {
          const input = await readJson(request);
          if (id === user.id && (!input.active || input.role !== 'admin'))
            throw fail(409, '본인 관리자 계정은 중지하거나 강등할 수 없습니다.');
          const updated = await accounts.updateUser(id, input);
          if (!updated.active) {
            authentication.revokeUser(id);
            await revoke(id);
          }
          json(response, 200, updated);
          return true;
        }
      }
      if (path.startsWith('/api/algorithms')) {
        requireUser(user);
        if (path === '/api/algorithms/validate' && request.method === 'POST') {
          const raw = request.headers['content-type']?.split(';')[0] === 'text/plain';
          const sourcePath = raw ? await readSourceFile(request) : null;
          const cancellation = new AbortController();
          const cancel = () => {
            if (!response.writableEnded) cancellation.abort();
          };
          response.once('close', cancel);
          if (response.destroyed) cancellation.abort();
          try {
            const source = sourcePath
              ? undefined
              : (await readJson(request, 2 * 1024 * 1024)).source;
            const result = await validateAlgorithm(
              source,
              user.id,
              sourcePath,
              cancellation.signal,
            );
            if (!response.destroyed) json(response, result.ok ? 200 : 400, result);
          } catch (error) {
            if (!response.destroyed)
              json(response, error.status || 400, {
                error: String(error.message).slice(0, 500),
                diagnostic: Number.isInteger(error.pos)
                  ? { offset: error.pos, line: error.loc.line, column: error.loc.column + 1 }
                  : null,
              });
            return true;
          } finally {
            response.removeListener('close', cancel);
            if (sourcePath) await unlink(sourcePath).catch(() => {});
          }
          return true;
        }
        if (path === '/api/algorithms' && request.method === 'GET') {
          json(response, 200, { algorithms: await accounts.list(user.id) });
          return true;
        }
        const sourceId = path.match(/^\/api\/algorithms\/([a-f0-9-]+)\/source$/)?.[1];
        if (sourceId && request.method === 'GET') {
          const opened = await accounts.openSource(user.id, sourceId);
          try {
            response.writeHead(200, {
              'Content-Type': 'text/plain; charset=utf-8',
              'X-Coinhunter-Metadata': encodeURIComponent(JSON.stringify(opened.metadata)),
            });
            await pipeline(opened.handle.createReadStream({ autoClose: false }), response);
          } finally {
            await opened.release();
          }
          return true;
        }
        const id = path.match(/^\/api\/algorithms\/([a-f0-9-]+)$/)?.[1];
        if (id && request.method === 'DELETE') {
          const revisions = url.searchParams.getAll('revision');
          const revision = Number(revisions[0]);
          if (
            revisions.length !== 1 ||
            !/^[0-9]+$/.test(revisions[0]) ||
            revision < 1 ||
            revision > 2147483647
          ) {
            json(response, 400, {
              error: '삭제할 알고리즘의 리비전을 1 이상의 정수로 지정하세요.',
              code: 'invalid_algorithm_revision',
            });
            return true;
          }
          await accounts.softDelete(user.id, id, revision);
          json(response, 200, { ok: true });
          return true;
        }
        if (id && request.method === 'GET') {
          if (url.searchParams.get('metadata') === '1')
            json(response, 200, await accounts.metadata(user.id, id));
          else {
            const sourcePath = await accounts.sourcePath(user.id, id);
            if ((await stat(sourcePath)).size > 2 * 1024 * 1024)
              throw fail(413, '큰 코드는 코드 파일 다운로드 경로를 사용하세요.');
            json(response, 200, await accounts.get(user.id, id));
          }
          return true;
        }
        if (
          (id && request.method === 'PUT') ||
          (path === '/api/algorithms' && request.method === 'POST')
        ) {
          if (id) await accounts.metadata(user.id, id);
          const raw = request.headers['content-type']?.split(';')[0] === 'text/plain';
          const sourcePath = raw ? await readSourceFile(request) : null;
          const cancellation = new AbortController();
          const cancel = () => cancellation.abort();
          response.once('close', cancel);
          if (response.destroyed) cancel();
          try {
            const input = sourcePath
              ? {
                  name: url.searchParams.get('name'),
                  revision: Number(url.searchParams.get('revision')),
                }
              : await readJson(request, 2 * 1024 * 1024);
            if (
              typeof input.name !== 'string' ||
              !input.name.trim() ||
              input.name.trim().length > 80
            )
              throw fail(400, '이름은 1~80자로 입력하세요.');
            if (!sourcePath && typeof input.source !== 'string')
              throw fail(400, '알고리즘 코드가 필요합니다.');
            const saved = await checkAndSave(user.id, id, input, sourcePath, cancellation.signal);
            if (saved && !response.destroyed) json(response, saved.status, saved.body);
          } finally {
            response.removeListener('close', cancel);
            if (sourcePath) await unlink(sourcePath).catch(() => {});
          }
          return true;
        }
      }
      if (path === '/api/history' && request.method === 'GET') {
        requireUser(user);
        json(response, 200, { history: await accounts.history(user.id) });
        return true;
      }
      return false;
    },
  };
}
