import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { randomUUID, createHash } from 'node:crypto';
import { cp, mkdir, readFile, readdir } from 'node:fs/promises';
import { join } from 'node:path';
import { totalmem, freemem, cpus } from 'node:os';
import { DEFAULT_MAP_SETTINGS } from '../../backend/node/src/game/maps.js';

const postgres = process.argv.includes('--postgresql');
const countsArgument = process.argv.find((arg) => arg.startsWith('--counts='));
const resumeDirectory = process.argv.find((arg) => arg.startsWith('--resume='))?.slice(9);
const counts = countsArgument ? countsArgument.slice(9).split(',').map(Number) : [8, 65];
assert.ok(counts.length && counts.every((count) => count === 8 || count === 65));
const operationsConnection = postgres ? process.env.COINHUNTER_TEST_POSTGRESQL : '';
const gamesConnection = postgres ? process.env.COINHUNTER_GAME_TEST_CONNECTION : '';
const restoredOperations = process.env.COINHUNTER_REHEARSAL_RESTORE_OPERATIONS;
const restoredGames = process.env.COINHUNTER_REHEARSAL_RESTORE_GAMES;
if (postgres) {
  assert.ok(
    operationsConnection && gamesConnection && restoredOperations && restoredGames,
    'Use four separate disposable PostgreSQL databases for the rehearsal and restore.',
  );
  assert.equal(
    new Set([operationsConnection, gamesConnection, restoredOperations, restoredGames]).size,
    4,
  );
}
process.env.Backend__Languages__CSharpBetaEnabled = 'true';
process.env.Backend__Languages__CSharpPolicyEnabled = 'true';
process.env.Backend__CSharpValidation__Enabled = 'true';
const { launchSplit, request } = await import('./backend-integration.js');
const { serviceAssembly } = await import('./backend-tools.js');

const extraEmails = Array.from(
  { length: Math.max(...counts) - 2 },
  (_, i) => `rehearsal-${i + 1}@company.test`,
);
const app = await launchSplit({
  postgres: operationsConnection,
  gamePostgres: gamesConnection,
  testAccounts: extraEmails,
  resumeDirectory,
  prepareTestAccounts: async (emails) => {
    const values = emails.map((email) => {
      const id = randomUUID();
      return `('${id}','${JSON.stringify({ id, email, active: true, role: 'admin' }).replaceAll("'", "''")}'::jsonb)`;
    });
    await postgresTool('psql', [
      '-X',
      '-v',
      'ON_ERROR_STOP=1',
      '-d',
      process.env.COINHUNTER_REHEARSAL_OPERATIONS_DB,
      '-c',
      `INSERT INTO coinhunter_operations.users(id,payload) VALUES ${values.join(',')}`,
    ]);
  },
  executionOverrides: {
    Backend__CSharpValidation__HostAssembly: serviceAssembly('CoinHunter.CSharp.Host'),
  },
});
const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const json = (method, body) => ({
  method,
  headers: { 'content-type': 'application/json' },
  body: JSON.stringify(body),
});
const call = async (client, path, options = {}, expected = 200) => {
  const response = await client(path, options);
  if (response.status !== expected) {
    throw Object.assign(
      new Error(
        `${options.method || 'GET'} ${path}: expected ${expected}, received ${response.status} ${JSON.stringify(response.body)}`,
      ),
      { status: response.status },
    );
  }
  return response.body;
};
const login = async (email) => {
  const client = app.client();
  const { user } = await call(client, '/api/auth/mock', json('POST', { email }));
  return { client, user };
};
const js = `module.exports=class Player { initialize(n,c,r){this.c=c;} getName(){return 'Rehearsal JS';}
moveNext(map,p,items){let target=-1,best=99999;for(let i=0;i<map.length;i++){if(map[i]<=0)continue;let d=Math.abs(i%this.c-p%this.c)+Math.abs(Math.floor(i/this.c)-Math.floor(p/this.c));if(d<best){best=d;target=i;}}if(target<0)return -1;let x=p%this.c,tx=target%this.c;return x<tx?2:x>tx?0:p<target?3:1;}}`;
const cs = `public class Player{int column;public void Initialize(int n,int c,int r){column=c;}public string GetName(){return "Rehearsal C#";}
public int MoveNext(int[] map,int p,int[] items){int target=-1;int best=99999;for(int i=0;i<map.Length;i++){if(map[i]<=0)continue;int d=System.Math.Abs(i%column-p%column)+System.Math.Abs(i/column-p/column);if(d<best){best=d;target=i;}}if(target<0)return -1;int x=p%column;int tx=target%column;return x<tx?2:x>tx?0:p<target?3:1;}}`;
let admin;
let viewer;
const results = [];
const timing = {
  maxReservedMemoryBytes: 0,
  maxReservedProcesses: 0,
  maxActive: 0,
  maxRunning: 0,
  minFreeMemoryBytes: freemem(),
  observedGames: 0,
  maxGamePeakMemoryBytes: 0,
};
const internalHeaders = { authorization: 'Bearer ' + app.key };

async function resourceSample(detail) {
  const response = await request(app.execution.port, '/internal/v1/resources', {
    headers: internalHeaders,
  });
  assert.equal(response.status, 200);
  const r = response.body;
  timing.maxReservedMemoryBytes = Math.max(timing.maxReservedMemoryBytes, r.reservedMemoryBytes);
  timing.maxReservedProcesses = Math.max(timing.maxReservedProcesses, r.reservedProcesses);
  timing.minFreeMemoryBytes = Math.min(timing.minFreeMemoryBytes, freemem());
  timing.maxActive = Math.max(timing.maxActive, detail.competition.qualification.active);
  return r;
}

async function pages(client, path, key = 'items') {
  let page = 1;
  const rows = [];
  while (true) {
    const value = await call(client, path + (path.includes('?') ? '&' : '?') + 'page=' + page);
    rows.push(...value[key]);
    if (rows.length >= value.total) return rows;
    assert.ok(value[key].length > 0, 'Pagination stopped before total');
    page++;
  }
}

async function replay(client, id, game, query) {
  const end = Date.now() + 30000;
  while (Date.now() < end) {
    const reply = await client(`/api/tournaments/${id}/games/${game.executionId}/replay?${query}`);
    if (reply.status === 200) return reply.body;
    if (reply.status !== 503 || reply.body?.code !== 'replay_preparing')
      throw new Error(`Replay ${game.executionId}: ${reply.status} ${JSON.stringify(reply.body)}`);
    await wait(250);
  }
  throw new Error('Replay indexing did not complete during rehearsal');
}

async function verifyReplays(id, games) {
  for (const game of games) {
    const start = await replay(viewer, id, game, 'offset=0');
    const end = await replay(viewer, id, game, `atMs=${start.durationMs}`);
    assert.equal(start.resultVersion, game.resultVersion);
    assert.ok(start.frames[0].game.players.every((p) => p.score === 0));
    const expected = game.players
      .map((p) => ({ playerId: p.playerId, score: p.score }))
      .sort((a, b) => a.playerId - b.playerId);
    assert.deepEqual(end.finalScores, expected);
    assert.deepEqual(
      end.frames.at(-1).game.players.map((p) => ({ playerId: p.id, score: p.score })),
      expected,
    );
    assert.equal(end.frames.at(-1).game.status, 'finished');
    assert.equal(end.frames.at(-1).index, start.totalFrames - 1);
  }
}

function verifyBracket(bracket, publicDetail) {
  for (const round of bracket.rounds)
    for (const group of round.groups) {
      const regular = group.games.filter(
        (row) => row.kind === 'regular' && row.game?.state === 'accepted',
      );
      assert.equal(regular.length, group.regularTotal);
      for (const slot of group.slots.filter((slot) => slot.ranking)) {
        const points = regular.reduce(
          (sum, row) => sum + row.game.players.find((p) => p.startSlot === slot.startSlot).score,
          0,
        );
        assert.equal(
          slot.ranking.score,
          points,
          'Bracket cumulative points differ from completed legs',
        );
        if (slot.ranking.tiebreakScore != null) {
          const tie = group.games.find(
            (row) => row.kind === 'tiebreak' && row.game?.state === 'accepted',
          );
          assert.equal(
            tie.game.players.find((p) => !p.bot && p.nickname === slot.player.nickname).score,
            slot.ranking.tiebreakScore,
          );
        }
      }
    }
  const final = bracket.rounds.find((round) => round.round === 'final').groups[0];
  const winner = final.slots.find((slot) => slot.ranking?.rank === 1);
  assert.equal(winner.player.nickname, publicDetail.competition.main.winner.nickname);
  assert.equal(winner.ranking.score, publicDetail.competition.main.winner.score);
}

async function observeFinishedGames(games) {
  for (const game of games) {
    const status = JSON.parse(
      await readFile(
        join(app.directory, 'execution', 'games', game.executionId, 'status.json'),
        'utf8',
      ),
    );
    if (!status.resourceUsage) continue;
    timing.observedGames++;
    timing.maxGamePeakMemoryBytes = Math.max(
      timing.maxGamePeakMemoryBytes,
      status.resourceUsage.peakMemoryBytes,
    );
  }
}

async function setupAccounts() {
  admin = (await login('admin@company.test')).client;
  const people = [await login('developer@company.test'), await login('tester@company.test')];
  for (const email of extraEmails) {
    const person = await login(email);
    await call(
      admin,
      `/api/admin/users/${person.user.id}`,
      json('PUT', { active: true, role: 'user' }),
    );
    people.push(person);
  }
  viewer = people[0].client;
  for (let i = 0; i < people.length; i++) {
    const person = people[i];
    person.language = i % 3 === 1 ? 'csharp' : 'javascript';
    await call(
      person.client,
      '/api/profile',
      json('PUT', { nickname: `Rehearsal ${i + 1}`, avatarId: 'kobi' }),
    );
    person.algorithm = await call(
      person.client,
      `/api/algorithms?name=Rehearsal-${i + 1}&language=${person.language}`,
      {
        method: 'POST',
        headers: { 'content-type': 'text/plain' },
        body: person.language === 'csharp' ? cs : js,
      },
      201,
    );
    if ((i + 1) % 10 === 0 || i + 1 === people.length)
      console.log(`Validated and saved ${i + 1}/${people.length} source files`);
  }
  return people;
}

async function prepareTournament(count, people) {
  const id = randomUUID();
  const adminPath = `/api/admin/tournaments/${id}`;
  const publicPath = `/api/tournaments/${id}`;
  const now = Date.now();
  let settings = {
    id,
    expectedRevision: 0,
    name: `${count}-entrant rehearsal`,
    description: 'Isolated rehearsal',
    opensAt: new Date(now - 60000).toISOString(),
    submissionDeadline: new Date(now + 3600000).toISOString(),
    startsAt: new Date(now + 7200000).toISOString(),
    capacity: count,
  };
  await call(admin, '/api/admin/tournaments', json('POST', settings), 201);
  const requirements = [
    ...(count > 64
      ? [
          ['qualifier', 'qualifier', 1],
          ['round16', 'regular', 1],
          ['round16', 'tiebreak', 16],
        ]
      : []),
    ['quarterfinal', 'regular', 2],
    ['quarterfinal', 'tiebreak', count > 64 ? 4 : 2],
    ['semifinal', 'regular', 3],
    ['semifinal', 'tiebreak', 1],
    ['final', 'regular', 3],
    ['final', 'tiebreak', 1],
  ];
  const assignments = [];
  for (const [round, kind, legs] of requirements)
    for (let leg = 1; leg <= legs; leg++) {
      let index = assignments.length;
      const tiles = Array(36).fill(0);
      for (const origin of [7, 14, 8]) {
        const x = origin % 6,
          y = Math.floor(origin / 6),
          value = [10, 30, 100, 200, 500][index % 5];
        index = Math.floor(index / 5);
        for (const mx of [x, 5 - x]) for (const my of [y, 5 - y]) tiles[my * 6 + mx] = value;
      }
      const { map } = await call(
        admin,
        adminPath + '/maps',
        json('POST', {
          name: `${round} ${kind} ${leg}`,
          description: '',
          columns: 6,
          rows: 6,
          tiles,
          settings: {
            ...DEFAULT_MAP_SETTINGS,
            actionMs: count === 8 ? 150 : 50,
            runningTimeMs: 1000,
            itemFirstMs: 300,
            itemIntervalMs: 1000,
            blackMatterIntervalMs: 500,
            destroyWallIntervalMs: 500,
            hurryUpRemovalIntervalMs: { 10: 100, 30: 100, 100: 100, 200: 100, 500: 100 },
          },
        }),
      );
      assignments.push({
        round,
        kind,
        leg,
        mapId: map.id,
        revision: map.revision,
        blackMatter: true,
        destroyWalls: true,
        seed: 1234 + assignments.length,
      });
    }
  let detail = await call(admin, adminPath);
  await call(
    admin,
    adminPath + '/schedule',
    json('PUT', { expectedRevision: detail.revision, assignments }),
  );
  detail = await call(admin, adminPath);
  await call(
    admin,
    adminPath + '/publication',
    json('PUT', { published: true, expectedRevision: detail.revision }),
  );
  await call(
    admin,
    '/api/admin/tournaments/banner',
    json('PUT', { tournamentId: id, title: `Rehearsal ${count}`, imageData: null }),
  );
  assert.equal((await call(viewer, '/api/tournaments/banner')).banner.tournamentId, id);
  for (const person of people.slice(0, count)) {
    const { submission } = await call(
      person.client,
      publicPath + '/submissions',
      json('POST', {
        requestId: randomUUID(),
        algorithmId: person.algorithm.id,
        revision: person.algorithm.revision,
      }),
    );
    await call(
      person.client,
      publicPath + `/submissions/${submission.id}/confirm`,
      json('POST', {}),
    );
  }
  detail = await call(admin, adminPath);
  assert.equal(detail.participants.length, count);
  assert.ok(detail.participants.every((p) => p.submission.confirmed));
  settings = {
    ...settings,
    expectedRevision: detail.revision,
    submissionDeadline: new Date(Date.now() + 1500).toISOString(),
    startsAt: new Date(Date.now() + 3500).toISOString(),
  };
  await call(admin, adminPath + '/settings', json('PUT', settings));
  console.log(`Rehearsal ${count}: all accounts submitted and confirmed; waiting for deadline`);
  return id;
}

async function runTournament(count, people, existingId) {
  const id = existingId || (await prepareTournament(count, people));
  const adminPath = `/api/admin/tournaments/${id}`;
  const publicPath = `/api/tournaments/${id}`;
  let detail = await call(admin, adminPath);
  assert.equal(detail.participants.length, count);
  assert.ok(detail.participants.every((p) => p.submission.confirmed));
  const started = Date.now();
  let restarted = !!existingId && count === 8 && !!detail.competition.main.mainCompletedAt,
    beforeRestart = [],
    bracketConfirmed = !!detail.competition.confirmation,
    lastProgress = '';
  const rechecked = new Set(),
    retried = new Set();
  const limit = Date.now() + 20 * 60 * 1000;
  while (Date.now() < limit) {
    detail = await call(admin, adminPath);
    const c = detail.competition;
    const summary = (await call(admin, adminPath + '/operations')).summary;
    timing.maxRunning = Math.max(timing.maxRunning, summary.running);
    await resourceSample(detail);
    const progress = `${count}: qualifier ${c.qualification.completed}/${c.qualification.total}, official ${summary.finalized}, queued ${summary.queued}, running ${summary.running}, review ${summary.review}`;
    if (progress !== lastProgress) {
      console.log(progress);
      lastProgress = progress;
    }
    if (c.readyForBracket && !c.confirmation) {
      const preview = await call(admin, adminPath + '/bracket/preview?seed=12345');
      try {
        await call(
          admin,
          adminPath + '/bracket/confirm',
          json('POST', { expectedRevision: preview.expectedRevision, seed: preview.seed }),
        );
        bracketConfirmed = true;
      } catch (error) {
        if (error.status !== 409) throw error;
      }
    }
    if (!restarted && count === 8 && summary.finalized >= 1 && summary.running >= 1) {
      beforeRestart = await pages(viewer, publicPath + '/games?state=completed');
      await app.stopHost(app.execution);
      await wait(2500);
      app.execution = await app.launch('CoinHunter.Execution.Host', app.execution.port);
      restarted = true;
      console.log('Execution host restarted during a later official game');
    }
    if (c.reviewRequired) throw new Error('Rehearsal has conflicting official results.');
    if (summary.review > 0) {
      const reviews = await pages(admin, adminPath + '/operations?state=review');
      for (const attempt of reviews.filter((a) => a.state === 'needs-review')) {
        if (attempt.canRecheck && !rechecked.has(attempt.executionId)) {
          rechecked.add(attempt.executionId);
          await call(
            admin,
            adminPath + '/operations/recheck',
            json('POST', { executionId: attempt.executionId, requestId: randomUUID() }),
            202,
          );
          console.log(
            `Administrator rechecked termination of ${attempt.executionId}: ${attempt.reason}`,
          );
        } else if (attempt.cleanupConfirmed && !retried.has(attempt.fixtureId)) {
          retried.add(attempt.fixtureId);
          const requestId = randomUUID();
          if (attempt.kind === 'qualifier') {
            const entryId = detail.participants.find((p) => p.nickname === attempt.entrant)?.id;
            assert.ok(entryId, 'Missing qualifier identity');
            await call(
              admin,
              adminPath + '/qualification/retry',
              json('POST', { entryId, requestId }),
              202,
            );
          } else
            await call(
              admin,
              adminPath + '/main/retry',
              json('POST', { executionId: attempt.executionId, requestId }),
              202,
            );
          console.log(`Administrator retried ${attempt.executionId}: ${attempt.reason}`);
        } else
          throw new Error(
            'Rehearsal requires unresolved administrator review: ' + JSON.stringify(attempt),
          );
      }
    }
    if (c.main.mainCompletedAt && !summary.cleanupPending) break;
    await wait(300);
  }
  assert.ok(detail.competition.main.mainCompletedAt, 'Complete tournament did not finish');
  assert.ok(bracketConfirmed);
  if (count === 8) assert.ok(restarted, 'Execution restart scenario was not exercised');
  if (count === 65) assert.equal(detail.competition.qualification.completed, 65);
  const completed = await pages(viewer, publicPath + '/games?state=completed');
  const attempts = await pages(admin, adminPath + '/operations');
  const accepted = attempts.filter((a) => a.state === 'accepted');
  assert.equal(new Set(accepted.map((a) => a.fixtureId)).size, accepted.length);
  assert.equal(completed.length, accepted.length);
  assert.deepEqual(
    new Set(completed.map((g) => g.executionId)),
    new Set(accepted.map((a) => a.executionId)),
  );
  assert.ok(
    completed.some(
      (g) =>
        g.players.some((p) => p.language === 'javascript') &&
        g.players.some((p) => p.language === 'csharp'),
    ),
  );
  if (count === 65) {
    const ranked = await pages(viewer, publicPath + '/qualification');
    assert.equal(ranked.length, 65);
    assert.equal(ranked.filter(row => row.selected).length, 64);
    const qualifierScores = new Map(completed.filter(game => game.kind === 'qualifier').map(game => {
      const player = game.players.find(p => !p.bot);
      return [player.nickname, player.score];
    }));
    for (const row of ranked) assert.equal(row.score, qualifierScores.get(row.nickname));
  }
  for (const old of beforeRestart)
    assert.deepEqual(
      completed.find((g) => g.executionId === old.executionId),
      old,
    );
  const history = await pages(admin, adminPath + '/operations?section=history');
  if (restarted)
    assert.ok(
      history.some((e) => e.kind === 'replacement'),
      'Automatic recovery did not leave an audit event',
    );
  const bracket = await call(viewer, publicPath + '/bracket');
  const publicDetail = await call(viewer, publicPath);
  assert.equal(publicDetail.tournament.status, 'completed');
  verifyBracket(bracket, publicDetail);
  await observeFinishedGames(completed);
  await verifyReplays(id, completed);
  console.log(
    `PASS ${count}-entrant tournament: ${completed.length} official games; ${attempts.length} attempts; ${history.length} history records; ${Math.round((Date.now() - started) / 1000)}s including replay verification`,
  );
  const result = { id, count, completed, bracket, publicDetail, history };
  results.push(result);
  return result;
}

async function postgresTool(tool, args) {
  const binary = process.env.COINHUNTER_POSTGRES_BIN
    ? join(process.env.COINHUNTER_POSTGRES_BIN, tool + '.exe')
    : tool;
  const child = spawn(binary, args, { windowsHide: true, stdio: ['ignore', 'ignore', 'pipe'] });
  let output = '';
  child.stderr.on('data', (chunk) => (output += chunk));
  const code = await new Promise((resolve, reject) => {
    child.once('error', reject);
    child.once('close', resolve);
  });
  assert.equal(code, 0, `${tool} failed: ${output}`);
}

async function restore() {
  await app.stopHost(app.operations);
  await app.stopHost(app.execution);
  const backup = join(app.directory, 'rehearsal-backup'),
    restored = join(app.directory, 'restored');
  await mkdir(backup);
  await mkdir(restored);
  for (const folder of ['operations', 'execution', 'exchange']) {
    await cp(join(app.directory, folder), join(backup, folder), {
      recursive: true,
      preserveTimestamps: true,
    });
    await cp(join(backup, folder), join(restored, folder), {
      recursive: true,
      preserveTimestamps: true,
    });
  }
  async function sourceManifest(root) {
    const path = join(root, 'operations', 'tournament-sources');
    const names = (await readdir(path)).sort();
    const manifest = [];
    for (const name of names.filter((name) => /\.(js|cs)$/.test(name)))
      manifest.push([
        name,
        createHash('sha256')
          .update(await readFile(join(path, name)))
          .digest('hex'),
      ]);
    return manifest;
  }
  const originals = await sourceManifest(app.directory);
  assert.ok(originals.length > 0);
  assert.deepEqual(await sourceManifest(restored), originals);
  const roots = {
    Backend__DataRoot: join(restored, 'operations'),
    Backend__ExecutionRoot: join(restored, 'execution'),
    Backend__ExchangeRoot: join(restored, 'exchange'),
  };
  if (postgres) {
    for (const kind of ['OPERATIONS', 'GAMES']) {
      const source = process.env[`COINHUNTER_REHEARSAL_${kind}_DB`],
        target = process.env[`COINHUNTER_REHEARSAL_RESTORE_${kind}_DB`];
      assert.ok(
        source && target && source !== target,
        'Specify disposable source and restore database names',
      );
      const file = join(backup, kind + '.dump');
      await postgresTool('pg_dump', ['-Fc', '-f', file, '-d', source]);
      await postgresTool('pg_restore', ['--exit-on-error', '-d', target, file]);
    }
    roots.ConnectionStrings__Operations = restoredOperations;
    roots.ConnectionStrings__Games = restoredGames;
  }
  app.execution = await app.launch('CoinHunter.Execution.Host', app.execution.port, roots);
  app.operations = await app.launch('CoinHunter.Operations.Api', app.operations.port, roots);
  admin = (await login('admin@company.test')).client;
  viewer = (await login('developer@company.test')).client;
  for (const result of results) {
    const p = `/api/tournaments/${result.id}`;
    assert.deepEqual(await call(viewer, p), result.publicDetail);
    assert.deepEqual(await call(viewer, p + '/bracket'), result.bracket);
    assert.deepEqual(await pages(viewer, p + '/games?state=completed'), result.completed);
    assert.deepEqual(
      await pages(admin, `/api/admin/tournaments/${result.id}/operations?section=history`),
      result.history,
    );
    await verifyReplays(result.id, result.completed);
    verifyBracket(result.bracket, result.publicDetail);
  }
  console.log(
    `PASS ${postgres ? 'PostgreSQL + files' : 'file stores'} backup and separate restore, all official game replays verified again`,
  );
}

let succeeded = false;
try {
  if (resumeDirectory) {
    admin = (await login('admin@company.test')).client;
    viewer = (await login('developer@company.test')).client;
    const { tournaments } = await call(admin, '/api/admin/tournaments');
    for (const count of counts) {
      const event = tournaments.find((t) => t.summary.name === `${count}-entrant rehearsal`);
      assert.ok(event, `No existing ${count}-entrant rehearsal found`);
      await runTournament(count, null, event.summary.id);
    }
  } else {
    const people = await setupAccounts();
    for (const count of counts) await runTournament(count, people);
  }
  await restore();
  console.log(
    'REHEARSAL CAPACITY ' +
      JSON.stringify({
        ...timing,
        logicalProcessors: cpus().length,
        totalHostMemoryBytes: totalmem(),
      }),
  );
  succeeded = true;
} finally {
  await app.close({ keep: !succeeded });
}
