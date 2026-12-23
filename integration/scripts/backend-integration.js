import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { randomUUID, randomBytes, createHash } from 'node:crypto';
import { mkdir, mkdtemp, readFile, writeFile, rm, readdir, realpath } from 'node:fs/promises';
import http from 'node:http';
import net from 'node:net';
import { resolve, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { serviceAssembly, serviceEnvironment } from './backend-tools.js';
import { createFrontendServer } from '../../frontend/server/frontend-server.js';
import { DEFAULT_MAP_SETTINGS, validateMapDocument } from '../../backend/node/src/game/maps.js';

const root = fileURLToPath(new URL('../../', import.meta.url));
const wait = (ms) => new Promise((resolveWait) => setTimeout(resolveWait, ms));
export async function freePort() {
  const server = net.createServer();
  await new Promise((resolveListen) => server.listen(0, '127.0.0.1', resolveListen));
  const port = server.address().port;
  await new Promise((resolveClose) => server.close(resolveClose));
  return port;
}
export function request(port, path, { method = 'GET', headers = {}, body } = {}) {
  return new Promise((resolveRequest, reject) => {
    const req = http.request(
      { hostname: '127.0.0.1', port, path, method, headers, timeout: 45000 },
      (res) => {
        const buffers = [];
        let bytes = 0;
        res.on('data', (chunk) => {
          bytes += chunk.length;
          if (bytes > 16 * 1024 * 1024) res.destroy(new Error('Unexpected response size'));
          else buffers.push(chunk);
        });
        res.once('error', reject);
        res.once('end', () => {
          const text = Buffer.concat(buffers).toString('utf8');
          let json;
          try {
            json = JSON.parse(text);
          } catch {
            /* source/HTML/SSE */
          }
          resolveRequest({ status: res.statusCode, headers: res.headers, text, body: json });
        });
      },
    );
    req.once('error', reject);
    req.once('timeout', () => req.destroy(new Error('Integration timeout')));
    req.end(body);
  });
}
export async function launchSplit({
  browser = false,
  postgres = '',
  gamePostgres = '',
  testAccounts = [],
  prepareTestAccounts,
  executionOverrides = {},
  resumeDirectory,
} = {}) {
  const parent = resolve(root, 'artifacts');
  await mkdir(parent, { recursive: true });
  const directory = resumeDirectory
    ? await realpath(resumeDirectory)
    : await mkdtemp(join(parent, 'backend-integration-'));
  if (resumeDirectory) {
    const prefix = join(await realpath(parent), 'backend-integration-');
    assert.ok(
      directory.startsWith(prefix) && !directory.slice(prefix.length).match(/[/\\]/),
      'Resume only an isolated integration directory.',
    );
  }
  const operationsPort = await freePort(),
    executionPort = await freePort(),
    publicPort = await freePort();
  const key = randomBytes(32).toString('base64url');
  const adminId = postgres ? null : randomUUID();
  const storage = {
    Backend__RepositoryRoot: root,
    Backend__DataRoot: join(directory, 'operations'),
    Backend__ExchangeRoot: join(directory, 'exchange'),
    Backend__ExecutionRoot: join(directory, 'execution'),
  };
  const operationsStorage = {
    Backend__OperationsStore: postgres ? 'postgresql' : 'file',
    ConnectionStrings__Operations: postgres || undefined,
  };
  const gameStorage = {
    Backend__GameStore: gamePostgres ? 'postgresql' : 'file',
    ConnectionStrings__Games: gamePostgres || undefined,
  };
  if (!postgres && !resumeDirectory) {
    await mkdir(join(directory, 'operations/accounts'), { recursive: true });
    await writeFile(
      join(directory, 'operations/accounts/store.json'),
      JSON.stringify({
        users: [
          { id: adminId, email: 'admin@company.test', active: true, role: 'admin' },
          ...testAccounts.map((email) => ({
            id: randomUUID(),
            email,
            active: true,
            role: 'admin',
          })),
        ],
        identities: [],
        algorithms: [],
        history: [],
        matches: [],
      }),
    );
  }
  async function maintenance(args, storageOverride = {}, service = 'CoinHunter.Operations.Api') {
    const child = spawn('dotnet', [serviceAssembly(service), 'maintenance', ...args], {
      cwd: join(root, 'backend'),
      windowsHide: true,
      stdio: ['ignore', 'pipe', 'pipe'],
      env: serviceEnvironment({
        ...storage,
        ...operationsStorage,
        ...gameStorage,
        ...storageOverride,
      }),
    });
    let output = '';
    for (const stream of [child.stdout, child.stderr])
      stream.on('data', (chunk) => {
        output = (output + chunk).slice(-4000);
      });
    const code = await new Promise((resolveExit, reject) => {
      child.once('error', reject);
      child.once('close', resolveExit);
    });
    return { code, output };
  }
  const hosts = [];
  async function launch(name, port, storageOverride = {}) {
    const child = spawn('dotnet', [serviceAssembly(name)], {
      cwd: join(root, 'backend'),
      windowsHide: true,
      env: serviceEnvironment({
        ASPNETCORE_ENVIRONMENT: 'Development',
        DOTNET_ENVIRONMENT: 'Development',
        COINHUNTER_INTERNAL_KEY: key,
        AUTH_MODE: 'mock',
        ...storage,
        Backend__ListenUrl: `http://127.0.0.1:${port}`,
        Backend__ExecutionUrl: `http://127.0.0.1:${executionPort}`,
        Backend__PublicUrl: `http://127.0.0.1:${publicPort}`,
        Backend__UseStdinControl: 'true',
        ...(name.includes('Operations')
          ? { ...operationsStorage, Backend__TrustedProxies__0: '127.0.0.1' }
          : { ...gameStorage, ...executionOverrides }),
        ...storageOverride,
      }),
      stdio: ['pipe', 'pipe', 'pipe'],
    });
    let output = '';
    for (const stream of [child.stdout, child.stderr])
      stream.on('data', (chunk) => {
        output = (output + chunk).slice(-16000);
      });
    child.stdin.on('error', () => {});
    const exited = new Promise((resolveExit, reject) => {
      child.once('error', reject);
      child.once('exit', resolveExit);
    });
    const host = { child, exited, port, output: () => output.replaceAll(key, '[internal-key]') };
    hosts.push(host);
    for (let i = 0; i < 80; i++) {
      if (child.exitCode !== null) throw new Error(host.output());
      try {
        if ((await request(port, '/health/live')).status === 200) return host;
      } catch {
        /* starting */
      }
      await wait(100);
    }
    throw new Error('Host startup failed: ' + host.output());
  }
  let web;
  const stopHost = async (host) => {
    if (host.child.exitCode !== null || host.child.signalCode !== null) return;
    host.child.stdin.end('shutdown\n');
    const timer = setTimeout(() => host.child.kill(), 15000);
    try {
      assert.equal(await host.exited, 0, host.output());
    } finally {
      clearTimeout(timer);
    }
  };
  const close = async ({ keep = false } = {}) => {
    if (web) await web.close();
    for (const host of [...hosts].reverse()) await stopHost(host);
    if (
      (!keep && directory.startsWith(parent + '\\')) ||
      (!keep && directory.startsWith(parent + '/'))
    )
      await rm(directory, { recursive: true, force: true });
  };
  try {
    if (postgres && !resumeDirectory) {
      for (const args of [
        ['postgres-status'],
        ['migrate-postgres'],
        ['initialize-postgres'],
        ['postgres-status'],
        ['bootstrap', 'admin@company.test', 'mock'],
      ]) {
        const result = await maintenance(args);
        assert.equal(result.code, 0, result.output);
      }
      if (testAccounts.length) {
        assert.ok(
          prepareTestAccounts,
          'PostgreSQL rehearsal account fixtures require a setup callback',
        );
        await prepareTestAccounts(testAccounts);
      }
    }
    if (gamePostgres && !resumeDirectory) {
      const result = await maintenance(['migrate-games'], {}, 'CoinHunter.Execution.Host');
      assert.equal(result.code, 0, result.output);
    }
    const execution = await launch('CoinHunter.Execution.Host', executionPort);
    const operations = await launch('CoinHunter.Operations.Api', operationsPort);
    web = createFrontendServer({
      operationsUrl: `http://127.0.0.1:${operationsPort}`,
      publicUrl: `http://127.0.0.1:${publicPort}`,
    });
    await new Promise((resolveListen) => web.server.listen(publicPort, '127.0.0.1', resolveListen));
    function client() {
      const jar = new Map();
      return async (path, options = {}) => {
        const response = await request(publicPort, path, {
          ...options,
          headers: {
            cookie: [...jar].map(([name, value]) => name + '=' + value).join('; '),
            ...options.headers,
          },
        });
        for (const cookie of response.headers['set-cookie'] || []) {
          const [name, value] = cookie.split(';')[0].split('=');
          jar.set(name, value);
        }
        return response;
      };
    }
    return {
      directory,
      key,
      adminId,
      maintenance,
      operations,
      execution,
      publicPort,
      client,
      close,
      stopHost,
      launch,
      hosts,
      browser,
    };
  } catch (error) {
    await close({ keep: true });
    throw error;
  }
}

export async function verifySplitBackend({ postgres = '' } = {}) {
  const app = await launchSplit({ postgres });
  let checks = 0;
  const check = async (name, action) => {
    await action();
    console.log('PASS ' + name);
    checks++;
  };
  const admin = app.client(),
    guest = app.client(),
    other = app.client();
  const json = (body) => ({
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify(body),
  });
  const expect = (response, status) => {
    assert.equal(response.status, status, response.text.slice(0, 1000));
    return response.body;
  };
  const example = await readFile(join(root, 'backend/node/examples/nearest-coin.js'), 'utf8');
  const sourceDirectory = join(
    app.directory,
    'operations/accounts',
    postgres ? 'postgresql-sources' : 'sources',
  );
  let algorithm, map, state, matchId, mapCopy, mapOrder, deletedMatchSource;
  const sharedRequestKey = randomUUID();
  try {
    await check('Business readiness and internal/browser authorization boundaries', async () => {
      expect(await request(app.operations.port, '/health/ready'), 200);
      expect(await request(app.execution.port, '/internal/v1/status'), 401);
      expect(
        await request(app.execution.port, '/internal/v1/status', {
          headers: { authorization: 'Bearer ' + app.key, origin: 'http://example.invalid' },
        }),
        403,
      );
      expect(await guest('/api/algorithms'), 401);
      expect(await guest('/api/admin/users'), 401);
      expect(await guest('/api/ai/connections'), 410);
      assert.equal((await guest('/editor')).status, 302);
    });
    await check(
      'Proxy rejects Host, Origin and forwarding spoofing; preserves opaque paths',
      async () => {
        expect(
          await request(app.publicPort, '/api/session', { headers: { host: 'example.invalid' } }),
          403,
        );
        expect(await guest('/api/session', { headers: { origin: 'http://example.invalid' } }), 403);
        expect(await guest('/api/session', { headers: { 'x-forwarded-for': '1.2.3.4' } }), 403);
        expect(await guest('/.env'), 404);
      },
    );
    await check('Login cookie and admin state from the sole C# store', async () => {
      const result = expect(
        await admin('/api/auth/mock', json({ email: 'admin@company.test' })),
        200,
      );
      if (postgres) {
        const email = 'tester@company.test';
        const [first, second] = await Promise.all(
          [app.client(), app.client()].map((client) => client('/api/auth/mock', json({ email }))),
        );
        assert.equal(expect(first, 200).user.id, expect(second, 200).user.id);
        app.adminId = result.user.id;
      }
      assert.equal(result.user.id, app.adminId);
      assert.equal(result.user.role, 'admin');
      assert.equal(expect(await admin('/api/session'), 200).user.id, app.adminId);
      const profile = { nickname: '코인탐험가', avatarId: 'nyangtami' };
      const profileWrite = { ...json(profile), method: 'PUT' };
      expect(await guest('/api/profile', profileWrite), 401);
      expect(
        await admin('/api/profile', {
          ...json({ ...profile, avatarId: 'invalid' }),
          method: 'PUT',
        }),
        400,
      );
      assert.deepEqual(expect(await admin('/api/profile', profileWrite), 200), profile);
      const updatedUser = expect(await admin('/api/session'), 200).user;
      assert.equal(updatedUser.nickname, profile.nickname);
      assert.equal(updatedUser.avatarId, profile.avatarId);
      assert.equal(updatedUser.role, 'admin');
      expect(await other('/api/auth/mock', json({ email: 'tester@company.test' })), 200);
      expect(await other('/api/admin/users'), 403);
      expect(
        await admin('/api/admin/users/' + app.adminId, {
          ...json({ active: false, role: 'user' }),
          method: 'PUT',
        }),
        409,
      );
    });
    await check(
      'Algorithm file streaming, private ownership and concurrent revision conflicts',
      async () => {
        algorithm = expect(
          await admin('/api/algorithms?name=sample', {
            method: 'POST',
            headers: { 'content-type': 'text/plain' },
            body: example,
          }),
          201,
        );
        assert.equal(algorithm.revision, 1);
        assert.equal(algorithm.validation.state, 'passed');
        const source = await admin(`/api/algorithms/${algorithm.id}/source`);
        assert.equal(source.text, example);
        assert.equal(
          JSON.parse(decodeURIComponent(source.headers['x-coinhunter-metadata'])).id,
          algorithm.id,
        );
        expect(await other(`/api/algorithms/${algorithm.id}/source`), 404);
        expect(await other(`/api/algorithms/${algorithm.id}`), 404);
        const url = `/api/algorithms/${algorithm.id}?name=sample&revision=1`;
        expect(
          await other(url, {
            method: 'PUT',
            headers: { 'content-type': 'text/plain' },
            body: example,
          }),
          404,
        );
        const invalidCreate = expect(
          await admin('/api/algorithms', json({ name: 'invalid', source: 'module.exports = ;' })),
          400,
        );
        assert.equal(invalidCreate.code, 'algorithm_validation_failed');
        assert.equal(invalidCreate.diagnostic.stage, 'syntax');
        const invalidEdit = expect(
          await admin(url, {
            method: 'PUT',
            headers: { 'content-type': 'text/plain' },
            body: 'module.exports = ;',
          }),
          400,
        );
        assert.equal(invalidEdit.code, 'algorithm_validation_failed');
        assert.deepEqual(expect(await admin('/api/algorithms'), 200).algorithms, [algorithm]);
        assert.equal((await admin(`/api/algorithms/${algorithm.id}/source`)).text, example);
        const edits = [example + '\n// revision 2a', example + '\n// revision 2b'];
        const results = await Promise.all(
          edits.map((body) =>
            admin(url, { method: 'PUT', headers: { 'content-type': 'text/plain' }, body }),
          ),
        );
        assert.deepEqual(results.map((result) => result.status).sort(), [200, 409]);
        const winner = results.findIndex((result) => result.status === 200);
        const updated = expect(results[winner], 200);
        assert.equal(updated.revision, 2);
        const latest = await admin(`/api/algorithms/${algorithm.id}/source`);
        expect(latest, 200);
        assert.equal(latest.text, edits[winner]);
        expect(
          await admin(url, {
            method: 'PUT',
            headers: { 'content-type': 'text/plain' },
            body: example,
          }),
          409,
        );
        const storePath = join(app.directory, 'operations/accounts/store.json');
        const files = await readdir(sourceDirectory);
        assert.equal(files.length, 2, 'Only the original and the winning revision files remain.');
        if (postgres) {
          await assert.rejects(readFile(storePath), { code: 'ENOENT' });
        } else {
          const metadata = JSON.parse(await readFile(storePath, 'utf8'));
          assert.equal(metadata.algorithms[0].source, undefined);
          assert.ok(metadata.algorithms[0].sourceKey);
        }
      },
    );
    await check(
      'Algorithm deletion is owner-only, revision-checked, repeatable and preserves stored files',
      async () => {
        const write = json({ name: 'algorithm for deletion', source: example });
        const saved = expect(await other('/api/algorithms', write), 201);
        const path = `/api/algorithms/${saved.id}`;
        const deleteRevision = (revision, client = other) =>
          client(`${path}?revision=${revision}`, { method: 'DELETE' });
        const updateRevision = (revision) =>
          other(path, {
            ...json({ name: saved.name, source: example + '\n// updated', revision }),
            method: 'PUT',
          });
        expect(await deleteRevision(1, guest), 401);
        expect(await deleteRevision(1, admin), 404);
        expect(
          await other(`/api/algorithms/${randomUUID()}?revision=1`, { method: 'DELETE' }),
          404,
        );
        expect(
          await other(path + '?revision=1', {
            method: 'DELETE',
            headers: { origin: 'https://other.example' },
          }),
          403,
        );
        for (const query of ['', '?revision=0', '?revision=no', '?revision=1&revision=1']) {
          assert.equal(
            expect(await other(path + query, { method: 'DELETE' }), 400).code,
            'invalid_algorithm_revision',
          );
        }
        const updated = expect(await updateRevision(1), 200);
        assert.equal(updated.revision, 2);
        expect(await deleteRevision(1), 409);
        assert.equal(expect(await other(path + '?metadata=1'), 200).revision, 2);

        const before = await readdir(sourceDirectory);
        const [saveResult, deleteResult] = await Promise.all([
          updateRevision(2),
          deleteRevision(2),
        ]);
        const currentRevision =
          saveResult.status === 200 ? expect(saveResult, 200).revision : updated.revision;
        if (saveResult.status === 200) {
          expect(deleteResult, 409);
          assert.equal(currentRevision, 3);
        } else {
          expect(saveResult, 404);
          assert.deepEqual(expect(deleteResult, 200), { ok: true });
        }
        assert.deepEqual(expect(await deleteRevision(currentRevision), 200), { ok: true });
        assert.deepEqual(expect(await deleteRevision(currentRevision), 200), { ok: true });
        expect(await deleteRevision(currentRevision, admin), 404);
        for (const suffix of ['', '?metadata=1', '/source'])
          expect(await other(path + suffix), 404);
        expect(await updateRevision(currentRevision), 404);
        expect(await other(path + '/validate', { method: 'POST' }), 404);
        assert.deepEqual(expect(await other('/api/algorithms?limit=1'), 200).algorithms, []);
        const after = new Set(await readdir(sourceDirectory));
        assert.ok(
          before.every((file) => after.has(file)),
          'Deletion removed an original source file.',
        );
      },
    );
    await check(
      'Real QuickJS preflight passes valid code and returns Korean unresolved diagnostics',
      async () => {
        expect(
          await admin('/api/algorithms/validate', {
            method: 'POST',
            headers: { 'content-type': 'text/plain' },
            body: example,
          }),
          200,
        );
        const failure = await admin('/api/algorithms/validate', {
          method: 'POST',
          headers: { 'content-type': 'text/plain' },
          body: example.replace('this.turn++;', 'undeclaredName++;'),
        });
        expect(failure, 400);
        assert.ok(failure.body.error);
        assert.ok(failure.body.diagnostic);
      },
    );
    await check('Prompt content/version generated from JS authority', async () => {
      const contract = expect(await admin('/api/algorithm-assistant/contract'), 200);
      const { loadAlgorithmContract } =
        await import('../../backend/node/src/algorithm-assistant/contract.js');
      assert.deepEqual(contract, await loadAlgorithmContract());
    });
    await check('Map draft/version/publish validation and published visibility', async () => {
      const tiles = Array(16).fill(0);
      for (const i of [5, 6, 9, 10]) tiles[i] = 10;
      const result = expect(
        await admin(
          '/api/admin/maps',
          json({
            name: 'integration',
            columns: 4,
            rows: 4,
            tiles,
            settings: {
              ...DEFAULT_MAP_SETTINGS,
              actionMs: 50,
              runningTimeMs: 1000,
              hurryUpRemovalIntervalMs: { 10: 100 },
            },
          }),
        ),
        201,
      );
      map = result.map;
      state = result.state;
      validateMapDocument(map, { published: true });
      const publish = expect(
        await admin(`/api/admin/maps/${map.id}/publish`, json({ revision: 1, expected: state })),
        200,
      );
      state = publish.state;
      assert.ok(expect(await guest('/api/maps'), 200).maps.some((item) => item.id === map.id));
      expect(
        await admin(
          `/api/admin/maps/${map.id}/publish`,
          json({ revision: 1, expected: { ...state, enabled: false } }),
        ),
        409,
      );
      expect(
        await admin(`/api/admin/maps/${map.id}/draft`, {
          ...json({ ...map, expectedRevision: 0 }),
          method: 'PUT',
        }),
        400,
      );
    });
    await check(
      'Map copy name conflicts, settings versions, array import and order CAS',
      async () => {
        const copy = expect(
          await admin(
            `/api/admin/maps/${map.id}/copy`,
            json({ name: 'integration copy', sourceRevision: 1 }),
          ),
          201,
        );
        mapCopy = copy.map;
        expect(
          await admin(
            `/api/admin/maps/${map.id}/copy`,
            json({ name: 'integration copy', sourceRevision: 1 }),
          ),
          409,
        );
        expect(
          await admin(
            '/api/admin/maps/validate-array',
            json({ columns: 4, rows: 4, source: 'new int[] {' + map.tiles.join(',') + '};' }),
          ),
          200,
        );
        assert.deepEqual(
          expect(await admin('/api/admin/maps/validate-json', json(map)), 200).map,
          map,
        );
        const setting = await admin(`/api/admin/maps/${copy.map.id}/settings`, {
          ...json({ settings: map.settings, expectedRevision: 1 }),
          method: 'PUT',
        });
        expect(setting, 200);
        assert.equal(setting.body.map.revision, 2);
        const list = expect(await admin('/api/admin/maps?includeSamples=1'), 200).maps.map(
          (item) => item.id,
        );
        mapOrder = [...list].reverse();
        expect(
          await admin('/api/admin/maps/order', {
            ...json({ ids: mapOrder, expectedIds: list }),
            method: 'PUT',
          }),
          200,
        );
        expect(
          await admin('/api/admin/maps/order', {
            ...json({ ids: list, expectedIds: list }),
            method: 'PUT',
          }),
          409,
        );
        if (postgres)
          assert.ok(!(await readdir(join(app.directory, 'operations'))).includes('maps'));
      },
    );
    await check(
      'Account match, idempotent retry, SSE completion and automatic history',
      async () => {
        const options = {
          algorithmId: algorithm.id,
          mapId: map.id,
          dummyCount: 1,
          blackMatter: false,
          destroyWalls: false,
          startSlot: 0,
          characterId: 'pengko',
        };
        const key = sharedRequestKey;
        matchId = expect(
          await admin('/api/matches', {
            ...json(Object.fromEntries(Object.entries(options).reverse())),
            headers: { 'content-type': 'application/json', 'idempotency-key': key },
          }),
          201,
        ).id;
        assert.equal(
          expect(
            await admin('/api/matches', {
              ...json(options),
              headers: { 'content-type': 'application/json', 'idempotency-key': key },
            }),
            201,
          ).id,
          matchId,
        );
        expect(await other(`/api/matches/${matchId}`), 404);
        const events = await admin(`/api/matches/${matchId}/events`);
        expect(events, 200);
        assert.match(events.text, /event: snapshot/);
        assert.match(events.text, /finished/);
        const history = expect(await admin('/api/history'), 200).history;
        assert.equal(history.length, 1);
        assert.equal(history[0].matchId, matchId);
      },
    );
    await check('Complete JSONL contains every judgement/action and receipt agrees', async () => {
      const recording = await admin(`/api/matches/${matchId}/recording`);
      expect(recording, 200);
      const rows = recording.text
        .trim()
        .split('\n')
        .map((line) => JSON.parse(line));
      assert.ok(rows.some((row) => row.type === 'algorithm-result'));
      assert.ok(rows.some((row) => row.type === 'action-completed'));
      assert.ok(rows.some((row) => row.type === 'finished'));
      for (let i = 0; i < rows.length; i++) assert.equal(rows[i].seq, i + 1);
      const result = expect(
        await request(app.execution.port, `/internal/v1/matches/${matchId}`, {
          headers: { authorization: 'Bearer ' + app.key },
        }),
        200,
      );
      assert.equal(result.result.recording.status, 'complete');
      assert.equal(result.result.recording.durableThroughSeq, rows.length);
      assert.equal(result.acknowledged, true);
      assert.equal(recording.text.includes(example), false);
    });
    await check('Guest practice and signed-in historical duel preserve ownership', async () => {
      const options = { mapId: map.id, dummyCount: 0, blackMatter: false, destroyWalls: false };
      const upload = (body) =>
        guest('/api/matches', {
          method: 'POST',
          headers: {
            'content-type': 'text/plain',
            'x-coinhunter-options': JSON.stringify(options),
            'idempotency-key': sharedRequestKey,
          },
          body,
        });
      const id = expect(await upload(example), 201).id;
      assert.equal(expect(await upload(example), 201).id, id);
      expect(await upload(example + '\n// distinct upload'), 409);
      expect(await guest(`/api/matches/${id}`, { method: 'DELETE' }), 200);
      expect(await guest('/api/history'), 401);
      expect(
        await guest(
          '/api/matches',
          json({ ...options, mode: 'duel', opponentHistoryId: matchId, source: example }),
        ),
        400,
      );
      const duel = expect(
        await admin(
          '/api/matches',
          json({ ...options, mode: 'duel', opponentHistoryId: matchId, algorithmId: algorithm.id }),
        ),
        201,
      ).id;
      const snapshot = expect(await admin(`/api/matches/${duel}`), 200);
      assert.equal(snapshot.game.players.length, 2);
      expect(await admin(`/api/matches/${duel}`, { method: 'DELETE' }), 200);
    });
    await check(
      'Deleted code stays unavailable to new matches and the original request can recover its prepared match',
      async () => {
        const participant = app.client();
        expect(await participant('/api/auth/mock', json({ email: 'developer@company.test' })), 200);
        const source = example + '\n// preserved original and match source';
        const saved = expect(
          await participant('/api/algorithms', json({ name: 'prepare before deletion', source })),
          201,
        );
        const settings = { mapId: map.id, dummyCount: 0, blackMatter: false, destroyWalls: false };
        const key = randomUUID();
        const prepare = (
          client = participant,
          revision = saved.revision,
          { requestKey, startSlot } = {},
        ) => {
          const request = json({
            ...settings,
            algorithmId: saved.id,
            algorithmRevision: revision,
            startSlot,
          });
          if (requestKey) request.headers['idempotency-key'] = requestKey;
          return client('/api/matches/prepare', request);
        };
        expect(await prepare(guest), 401);
        assert.equal(expect(await prepare(admin), 404).code, 'match_algorithm_unavailable');
        assert.equal(
          expect(await prepare(participant, saved.revision + 1), 409).code,
          'match_algorithm_changed',
        );

        const pending = expect(
          await prepare(participant, saved.revision, { requestKey: key }),
          201,
        );
        assert.equal(pending.state, 'prepared');
        assert.equal(pending.players.length, 1);
        assert.equal(pending.players[0].score, 0);
        assert.equal(pending.players[0].turn, 0);
        expect(
          await participant(`/api/algorithms/${saved.id}?revision=${saved.revision}`, {
            method: 'DELETE',
          }),
          200,
        );
        assert.deepEqual(
          expect(await prepare(participant, saved.revision, { requestKey: key }), 201),
          pending,
        );
        expect(await prepare(participant, saved.revision, { requestKey: key, startSlot: 1 }), 409);
        assert.equal(
          expect(await prepare(admin, saved.revision, { requestKey: key }), 404).code,
          'match_algorithm_unavailable',
        );
        assert.equal(
          expect(await prepare(participant, saved.revision, { requestKey: randomUUID() }), 404)
            .code,
          'match_algorithm_unavailable',
        );

        const matchPath = `/api/matches/${pending.id}`;
        expect(await participant(matchPath + '/start', { method: 'POST' }), 200);
        const events = await participant(matchPath + '/events');
        expect(events, 200);
        assert.match(events.text, /finished/);
        const history = expect(await participant('/api/history'), 200).history.find(
          (row) => row.matchId === pending.id,
        );
        assert.equal(history?.sourceHash, saved.sourceHash);
        expect(await participant(matchPath + '/recording'), 200);
        const retainedFiles = [];
        for (const file of (await readdir(sourceDirectory)).filter((name) =>
          name.endsWith('.js'),
        )) {
          const path = join(sourceDirectory, file);
          if ((await readFile(path, 'utf8')) === source) retainedFiles.push(path);
        }
        assert.equal(retainedFiles.length, 2, 'Expected the original and its match snapshot.');
        deletedMatchSource = { saved, history, source, retainedFiles, settings };
      },
    );
    await check(
      'Operations outage/restart retains engine progress and applies final once',
      async () => {
        const id = expect(
          await admin(
            '/api/matches',
            json({
              mapId: map.id,
              dummyCount: 0,
              blackMatter: false,
              destroyWalls: false,
              algorithmId: algorithm.id,
            }),
          ),
          201,
        ).id;
        await app.stopHost(app.operations);
        await wait(1500);
        const restarted = await app.launch('CoinHunter.Operations.Api', app.operations.port);
        app.operations = restarted;
        // Memory sessions deliberately require login after restart.
        assert.equal(expect(await admin('/api/session'), 200).user, null);
        expect(await admin('/api/auth/mock', json({ email: 'admin@company.test' })), 200);
        assert.deepEqual(
          expect(await admin('/api/admin/maps?includeSamples=1'), 200).maps.map((item) => item.id),
          mapOrder,
        );
        assert.deepEqual(
          expect(await admin(`/api/admin/maps/${mapCopy.id}/preview?revision=1`), 200).map,
          mapCopy,
        );
        assert.equal(
          expect(await admin(`/api/admin/maps/${mapCopy.id}/draft`), 200).map.revision,
          2,
        );
        assert.ok(
          expect(await guest('/api/maps'), 200).maps.some(
            (item) => item.id === map.id && item.revision === 1,
          ),
        );
        const deliveries = await Promise.all([
          admin('/api/history'),
          admin('/api/history'),
          admin('/api/history'),
        ]);
        for (const response of deliveries)
          assert.equal(
            expect(response, 200).history.filter((item) => item.matchId === id).length,
            1,
          );
      },
    );
    await check(
      'Algorithm and match history pages are bounded and scoped to the signed-in owner',
      async () => {
        expect(await other('/api/auth/mock', json({ email: 'tester@company.test' })), 200);
        for (const name of ['owned-first', 'owned-second']) {
          expect(await other('/api/algorithms', json({ name, source: example })), 201);
        }
        const first = expect(await other('/api/algorithms?limit=1'), 200);
        assert.deepEqual(
          first.algorithms.map((item) => item.name),
          ['owned-first'],
        );
        assert.equal(first.nextOffset, 1);
        const second = expect(await other('/api/algorithms?limit=1&offset=1'), 200);
        assert.deepEqual(
          second.algorithms.map((item) => item.name),
          ['owned-second'],
        );
        assert.equal(second.nextOffset, null);
        assert.equal(first.algorithms[0].sourceKey, undefined);
        assert.equal(
          expect(await admin('/api/algorithms?limit=1'), 200).algorithms[0].id,
          algorithm.id,
        );
        expect(await admin('/api/algorithms?limit=0'), 400);
        expect(await admin('/api/history?offset=-1'), 400);
        expect(await admin('/api/history?limit=1&cursor=invalid'), 400);
        const invalidTimestamp = Buffer.from(
          JSON.stringify(['bad\u0000date', randomUUID()]),
        ).toString('base64url');
        expect(await admin('/api/history?limit=1&cursor=' + invalidTimestamp), 400);

        const all = expect(await admin('/api/history'), 200).history;
        assert.ok(all.length > 1);
        const firstHistory = expect(await admin('/api/history?limit=1'), 200);
        assert.equal(typeof firstHistory.nextCursor, 'string');
        const nextHistory = expect(
          await admin('/api/history?limit=1&cursor=' + encodeURIComponent(firstHistory.nextCursor)),
          200,
        );
        assert.deepEqual([...firstHistory.history, ...nextHistory.history], all.slice(0, 2));
        assert.equal(firstHistory.history[0].sourceKey, undefined);
        assert.equal(firstHistory.history[0].ownerId, undefined);
        assert.deepEqual(expect(await other('/api/history?limit=1'), 200), {
          history: [],
          nextCursor: null,
        });
      },
    );
    await check('Suspending an account during a streamed upload blocks the save', async () => {
      const login = await other('/api/auth/mock', json({ email: 'tester@company.test' }));
      const userId = expect(login, 200).user.id;
      const cookie = login.headers['set-cookie'].map((value) => value.split(';')[0]).join('; ');
      const previousFiles = (await readdir(sourceDirectory)).sort();
      const exchange = join(app.directory, 'exchange');
      const previousUploads = await readdir(exchange);
      const upload = http.request({
        hostname: '127.0.0.1',
        port: app.publicPort,
        path: '/api/algorithms?name=suspended-upload',
        method: 'POST',
        headers: { cookie, 'content-type': 'text/plain' },
      });
      const result = new Promise((resolveUpload) => {
        upload.once('error', resolveUpload);
        upload.once('response', (response) => {
          response.once('error', resolveUpload);
          response.once('end', () => resolveUpload(response.statusCode));
          response.resume();
        });
      });
      upload.setTimeout(15000, () => upload.destroy(new Error('Upload timeout')));
      try {
        upload.write('// First chunk before suspension\n');
        const deadline = Date.now() + 7000;
        let staged = false;
        while (Date.now() < deadline && !staged) {
          staged = (await readdir(exchange)).some(
            (file) => file.endsWith('.tmp') && !previousUploads.includes(file),
          );
          if (!staged) await wait(25);
        }
        assert.ok(staged, 'The upload did not reach the temporary exchange directory');
        expect(
          await admin('/api/admin/users/' + userId, {
            ...json({ active: false, role: 'user' }),
            method: 'PUT',
          }),
          200,
        );
        upload.end(example);
        assert.equal(await result, 403);
        expect(await other('/api/algorithms'), 401);
        assert.deepEqual((await readdir(sourceDirectory)).sort(), previousFiles);
        assert.ok((await readdir(exchange)).every((file) => previousUploads.includes(file)));
      } finally {
        upload.destroy();
      }
    });
    await check(
      'Real maintenance CLI is offline-only and accepts inspect/grant arguments',
      async () => {
        assert.notEqual(
          (await app.maintenance(['inspect'])).code,
          0,
          'An active Operations writer blocks maintenance',
        );
        await app.stopHost(app.operations);
        for (const args of [
          ['inspect'],
          ['grant', app.adminId],
          ['bootstrap', 'admin@company.test', 'mock'],
          ['reconcile'],
        ]) {
          const result = await app.maintenance(args);
          assert.equal(result.code, 0, result.output);
        }
      },
    );
    await check('Reconciliation preserves deleted code and its playable match record', async () => {
      const { saved, history, source, retainedFiles, settings } = deletedMatchSource;
      const orphan = join(sourceDirectory, randomUUID() + '.js');
      await writeFile(orphan, '// unreferenced source fixture', { flag: 'wx' });
      const cleanup = await app.maintenance(['reconcile', '--apply']);
      assert.equal(cleanup.code, 0, cleanup.output);
      await assert.rejects(readFile(orphan), { code: 'ENOENT' });
      for (const file of retainedFiles) assert.equal(await readFile(file, 'utf8'), source);

      app.operations = await app.launch('CoinHunter.Operations.Api', app.operations.port);
      const participant = app.client();
      expect(await participant('/api/auth/mock', json({ email: 'developer@company.test' })), 200);
      const path = `/api/algorithms/${saved.id}`;
      expect(await participant(path + '/source'), 404);
      assert.deepEqual(expect(await participant('/api/algorithms'), 200).algorithms, []);
      assert.deepEqual(
        expect(await participant(`${path}?revision=${saved.revision}`, { method: 'DELETE' }), 200),
        { ok: true },
      );
      assert.deepEqual(
        expect(await participant('/api/history'), 200).history.find((row) => row.id === history.id),
        history,
      );
      expect(await participant(`/api/matches/${history.matchId}/recording`), 200);
      const replay = expect(
        await participant(
          '/api/matches/prepare',
          json({ ...settings, mode: 'duel', opponentHistoryId: history.id, source: example }),
        ),
        201,
      );
      expect(await participant(`/api/matches/${replay.id}`, { method: 'DELETE' }), 200);
    });
    if (
      expect(await guest('/api/languages'), 200).languages.some(
        (entry) => entry.id === 'csharp' && entry.enabled,
      )
    ) {
      await check(
        'C# save requires a passing check and retains the original on compile failure',
        async () => {
          const client = app.client();
          expect(await client('/api/auth/mock', json({ email: 'admin@company.test' })), 200);
          const source = await readFile(
            join(root, 'backend/samples/csharp/nearest-coin.cs'),
            'utf8',
          );
          const saved = expect(
            await client('/api/algorithms', json({ name: 'C# save', language: 'csharp', source })),
            201,
          );
          assert.ok(['passed', 'warning'].includes(saved.validation.state));
          const path = `/api/algorithms/${saved.id}`;
          const invalid = expect(
            await client(path, {
              ...json({
                name: 'invalid C# save',
                source: 'public class Player {',
                revision: saved.revision,
              }),
              method: 'PUT',
            }),
            400,
          );
          assert.equal(invalid.code, 'algorithm_validation_failed');
          assert.equal(invalid.diagnostic.stage, 'compile');
          assert.deepEqual(expect(await client(path + '?metadata=1'), 200), saved);
          assert.equal((await client(path + '/source')).text, source);
        },
      );
    }
    console.log(`Split backend: ${checks} integration groups passed.`);
  } catch (error) {
    console.error('Integration fixtures retained at ' + app.directory);
    for (const host of app.hosts) {
      if (/fail:|Unhandled exception/.test(host.output()))
        console.error(host.output().slice(-6000));
    }
    await app.close({ keep: true });
    throw error;
  }
  await app.close();
}
async function verifyOperationsImport(postgres) {
  const app = await launchSplit();
  const storage = {
    Backend__OperationsStore: 'postgresql',
    ConnectionStrings__Operations: postgres,
  };
  const json = (body) => ({
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify(body),
  });
  const expect = (response, status) => {
    assert.equal(response.status, status, response.text.slice(0, 1000));
    return response.body;
  };
  const cli = async (args, message) => {
    const result = await app.maintenance(args, storage);
    assert.equal(result.code, 0, result.output);
    assert.match(result.output, message);
  };
  try {
    const admin = app.client();
    const login = () => admin('/api/auth/mock', json({ email: 'admin@company.test' }));
    assert.equal(expect(await login(), 200).user.id, app.adminId);
    const source = await readFile(join(root, 'backend/node/examples/nearest-coin.js'), 'utf8');
    const algorithm = expect(
      await admin('/api/algorithms', json({ name: 'file algorithm', source })),
      201,
    );
    const algorithmPath = '/api/algorithms/' + algorithm.id;
    const { publication } = expect(
      await admin(algorithmPath + '/publication?expectedPublicationId=', {
        ...json({ revision: algorithm.revision }),
        method: 'PUT',
      }),
      200,
    );
    const revisedSource = source + '\n// stored revision after publication';
    expect(
      await admin(algorithmPath, {
        ...json({
          name: 'file algorithm revised',
          source: revisedSource,
          revision: algorithm.revision,
        }),
        method: 'PUT',
      }),
      200,
    );
    const tiles = Array(16).fill(0);
    for (const index of [5, 6, 9, 10]) tiles[index] = 10;
    const { map, state } = expect(
      await admin(
        '/api/admin/maps',
        json({
          name: 'file published map',
          columns: 4,
          rows: 4,
          tiles,
          settings: { ...DEFAULT_MAP_SETTINGS, actionMs: 50, runningTimeMs: 1000 },
        }),
      ),
      201,
    );
    expect(
      await admin(`/api/admin/maps/${map.id}/publish`, json({ revision: 1, expected: state })),
      200,
    );
    const options = {
      mapId: map.id,
      dummyCount: 0,
      blackMatter: false,
      destroyWalls: false,
      algorithmId: algorithm.id,
    };
    const id = expect(await admin('/api/matches', json(options)), 201).id;
    const matchPath = '/api/matches/' + id;
    expect(await admin(matchPath + '/events'), 200);
    assert.equal(expect(await admin('/api/history'), 200).history[0].id, id);
    const recorded = await admin(matchPath + '/recording');
    expect(recorded, 200);
    const accountPath = join(app.directory, 'operations/accounts/store.json');
    let acknowledged = false;
    const deadline = Date.now() + 6000;
    while (!acknowledged && Date.now() < deadline) {
      const snapshot = JSON.parse(await readFile(accountPath, 'utf8'));
      acknowledged = snapshot.matches.some((match) => match.id === id && match.acknowledged);
      if (!acknowledged) await wait(25);
    }
    assert.ok(acknowledged, 'File-mode result acknowledgement did not settle');
    await app.stopHost(app.operations);
    const originalMetadata = await readFile(accountPath, 'utf8');

    await cli(['postgres-status'], /schema: v0 of v\d+/);
    await cli(['migrate-postgres'], /schema v\d+ is current/);
    const startOperations = () =>
      app.launch('CoinHunter.Operations.Api', app.operations.port, storage);
    await assert.rejects(startOperations, /maintenance migrate-operations --apply/);
    await cli(
      ['migrate-operations'],
      /Dry run: 1 users, 0 identities, 1 algorithms, 1 matches, 1 history/,
    );
    await cli(
      ['migrate-operations', '--apply'],
      /Import committed:.*1 custom maps, 1 map revisions/,
    );
    await cli(['migrate-operations', '--apply'], /Already present:/);
    assert.equal(await readFile(accountPath, 'utf8'), originalMetadata);

    app.operations = await startOperations();
    assert.equal(expect(await login(), 200).user.id, app.adminId);
    const importedAlgorithm = expect(await admin(algorithmPath), 200);
    assert.equal(importedAlgorithm.source, revisedSource);
    assert.deepEqual(importedAlgorithm.publication, publication);
    assert.equal(expect(await admin(matchPath), 200).game.status, 'finished');
    const importedRecording = await admin(matchPath + '/recording');
    expect(importedRecording, 200);
    assert.equal(importedRecording.text, recorded.text);
    assert.deepEqual(expect(await admin(`/api/admin/maps/${map.id}/draft`), 200).map, map);
    const duel = expect(
      await admin('/api/matches', json({ ...options, mode: 'duel', opponentHistoryId: id })),
      201,
    ).id;
    expect(await admin('/api/matches/' + duel, { method: 'DELETE' }), 200);
    const challenger = app.client();
    expect(await challenger('/api/auth/mock', json({ email: 'tester@company.test' })), 200);
    const { opponents } = expect(await challenger('/api/algorithm-opponents'), 200);
    assert.equal(opponents[0].id, publication.id);
    const publicMatch = expect(
      await challenger(
        '/api/matches/prepare',
        json({
          mapId: map.id,
          dummyCount: 2,
          blackMatter: false,
          destroyWalls: false,
          mode: 'public-duel',
          source,
          opponentRegistrationId: publication.id,
          opponentRegistrationVersion: publication.revision,
        }),
      ),
      201,
    );
    assert.deepEqual(
      publicMatch.players.map((player) => player.role),
      ['current', 'opponent', 'bot', 'bot'],
    );
    assert.equal(publicMatch.players[1].name, 'file algorithm');
    expect(await challenger('/api/matches/' + publicMatch.id, { method: 'DELETE' }), 200);
    console.log(
      'PASS file to PostgreSQL with real CLI, completed game, archive duel, map, and pinned registered source bytes',
    );
  } finally {
    await app.close();
  }
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const importFile = process.argv.includes('--postgresql-import');
  const postgres = process.argv.includes('--postgresql');
  if ((postgres || importFile) && !process.env.COINHUNTER_TEST_POSTGRESQL)
    throw new Error('Set COINHUNTER_TEST_POSTGRESQL to a disposable integration database.');
  if (importFile) await verifyOperationsImport(process.env.COINHUNTER_TEST_POSTGRESQL);
  else
    await verifySplitBackend({ postgres: postgres ? process.env.COINHUNTER_TEST_POSTGRESQL : '' });
}
