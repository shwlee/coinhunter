import assert from 'node:assert/strict';
import { chromium } from 'playwright-core';
import { fileURLToPath } from 'node:url';
import { randomUUID } from 'node:crypto';
import { copyFile, readFile, rename, writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { launchSplit } from './backend-integration.js';
import { DEFAULT_MAP_SETTINGS } from '../../backend/node/src/game/maps.js';

const navigationAdmin = 'navigation-admin@company.test';
const app = await launchSplit({ testAccounts: [navigationAdmin] });
const base = `http://127.0.0.1:${app.publicPort}`;
let browser;
const errors = [];
try {
  browser = await chromium.launch({
    executablePath:
      process.env.COINHUNTER_BROWSER || 'C:/Program Files/Google/Chrome/Application/chrome.exe',
    headless: true,
  });
  const adminContext = await browser.newContext({ viewport: { width: 1440, height: 1000 } });
  const admin = await adminContext.newPage();
  admin.on('pageerror', (error) => errors.push(error.message));
  assert.equal((await admin.goto(base + '/admin/tournaments')).status(), 401);
  assert.equal(new URL(admin.url()).pathname, '/errors/401');
  await admin.getByRole('heading', { name: '로그인이 필요합니다' }).waitFor();
  await admin.getByRole('link', { name: '로그인', exact: true }).click();
  await admin.waitForURL('**/signin**');
  assert.equal(new URL(admin.url()).searchParams.get('next'), '/admin/tournaments');
  await admin.selectOption('#identity', 'admin@company.test');
  await admin.click('#authenticate');
  await admin.waitForURL(base + '/admin/tournaments');
  await admin.click('#new-event');
  await admin.fill('#name', 'Browser tournament');
  await admin.fill('#description', 'Private map browser check');
  await admin.locator('#settings-form button[type=submit]').click();
  await admin.waitForURL(/\/admin\/tournaments\/[0-9a-f-]{36}$/);
  const eventUrl = admin.url(),
    id = eventUrl.split('/').pop();
  await admin.locator('#description').waitFor();
  const eventApi = `/api/admin/tournaments/${id}`;
  await admin.evaluate(async (eventApi) => {
    const current = await (await fetch(eventApi)).json();
    const { id, name, opensAt, submissionDeadline, startsAt, capacity } = current.summary;
    const response = await fetch(`${eventApi}/settings`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        id,
        name,
        opensAt,
        submissionDeadline,
        startsAt,
        capacity,
        description: 'Updated by another administrator',
        expectedRevision: current.revision,
      }),
    });
    if (!response.ok) throw new Error(await response.text());
  }, eventApi);
  const [testRefresh] = await Promise.all([
    admin.waitForResponse((response) => response.url() === base + eventApi),
    admin.click('#test-refresh'),
  ]);
  await testRefresh.finished();
  await admin.fill('#name', 'Stale administrator edit');
  const [conflict] = await Promise.all([
    admin.waitForResponse((response) => response.url() === base + eventApi + '/settings'),
    admin.locator('#settings-form button[type=submit]').click(),
  ]);
  assert.equal(conflict.status(), 409);
  const preserved = await admin.evaluate(
    async (eventApi) => (await fetch(eventApi)).json(),
    eventApi,
  );
  assert.equal(preserved.summary.name, 'Browser tournament');
  assert.equal(preserved.summary.description, 'Updated by another administrator');
  await admin.reload();
  await admin.click('#new-map');
  await admin.waitForURL('**/maps/editor');
  const map = {
    schemaVersion: 1,
    id: 'browser-private',
    revision: 1,
    name: 'Private browser map',
    description: '',
    columns: 6,
    rows: 6,
    tiles: Array.from({ length: 36 }, (_, i) => ([14, 15, 20, 21].includes(i) ? 10 : 0)),
    settings: DEFAULT_MAP_SETTINGS,
  };
  await admin.locator('#map-json-file').setInputFiles({
    name: 'map.json',
    mimeType: 'application/json',
    buffer: Buffer.from(JSON.stringify(map)),
  });
  await admin.locator('#save-map:enabled').waitFor();
  assert.equal(await admin.locator('#publish-map').isVisible(), false);
  await admin.click('#save-map');
  await admin.locator('#save-dialog').waitFor({ state: 'visible' });
  await admin.locator('#save-form button[type=submit]').click();
  await admin.locator('#save-dialog').waitFor({ state: 'hidden' });
  const mapUrl = admin.url();
  const parsedMapUrl = new URL(mapUrl);
  assert.match(parsedMapUrl.searchParams.get('mapId'), /^event-map-[a-f0-9]{32}$/);
  const mapDestination = parsedMapUrl.pathname + parsedMapUrl.search;
  await admin.locator('.map-heading a').click();
  await admin.waitForURL(eventUrl);
  await admin.locator('#private-maps').getByText('Private browser map').waitFor();
  const regular = admin.locator(
    '#schedule-rows tr[data-round="round16"][data-kind="regular"] select.assigned-map',
  );
  await regular.selectOption({ index: 1 });
  await admin.locator('#schedule-form button[type=submit]').click();
  await admin.getByText('차전별 맵 배정을 저장했습니다.').waitFor();
  const assignedMap = await regular.inputValue();
  const nextGame = admin.locator('#schedule-rows tr[data-round="quarterfinal"][data-leg="1"]');
  await nextGame.locator('input.black').check();
  await admin.selectOption('#test-map', assignedMap);
  const renameButton = admin.getByRole('button', { name: 'Private browser map 이름 변경' });
  await renameButton.click();
  assert.equal(await admin.locator('#rename-map-name').inputValue(), 'Private browser map');
  await admin.fill('#rename-map-name', 'Renamed browser map');
  await admin.click('#save-map-name');
  await admin.locator('#rename-map-dialog').waitFor({ state: 'hidden' });
  await admin.locator('#private-maps').getByText('Renamed browser map', { exact: true }).waitFor();
  assert.equal(await regular.inputValue(), assignedMap);
  assert.equal(
    await regular.locator('option:checked').textContent(),
    'Renamed browser map · 배정 v1',
  );
  assert.equal(await nextGame.locator('input.black').isChecked(), true);
  assert.equal(await admin.locator('#test-map').inputValue(), assignedMap);
  assert.equal(
    await admin.locator('#test-map option:checked').textContent(),
    'Renamed browser map · 배정 v1',
  );
  const mapContext = await browser.newContext();
  const mapPage = await mapContext.newPage();
  assert.equal((await mapPage.goto(mapUrl)).status(), 401);
  for (let attempt = 0; attempt < 2; attempt++) {
    await mapPage.waitForURL('**/errors/401?next=*');
    assert.equal(new URL(mapPage.url()).searchParams.get('next'), mapDestination);
    await mapPage.getByRole('link', { name: '로그인', exact: true }).click();
    await mapPage.waitForURL('**/signin**');
    assert.equal(new URL(mapPage.url()).searchParams.get('next'), mapDestination);
    await mapPage.selectOption('#identity', 'admin@company.test');
    await mapPage.click('#authenticate');
    await mapPage.waitForURL(mapUrl);
    await mapPage
      .locator('#map-identity')
      .filter({ hasText: 'Renamed browser map · v2' })
      .waitFor();
    if (attempt === 0) {
      await mapPage.bringToFront();
      assert.equal(
        (await mapContext.request.post(base + '/api/auth/logout', { data: {} })).status(),
        200,
      );
    }
  }
  await mapContext.close();
  await admin.bringToFront();
  await admin.click('#publish');
  await admin.getByText('대회를 게시했습니다.').waitFor();
  await admin.click('#public-link');
  await admin.waitForURL(base + `/events/${id}`);
  await admin.locator('#account-bar .admin-link').click();
  await admin.waitForURL(base + '/admin');
  await admin.goto(eventUrl);
  const trialCode = await admin.evaluate(async () => {
    const reply = await fetch('/api/algorithms?name=AdminTrial&language=javascript', {
      method: 'POST',
      headers: { 'Content-Type': 'text/plain' },
      body: "module.exports=class{initialize(n,c){this.c=c;}getName(){return 'trial';}moveNext(m,p){let t=m.findIndex(v=>v>0);if(t<0)return -1;let x=p%this.c,tx=t%this.c;return x<tx?2:x>tx?0:p<t?3:1;}}",
    });
    if (!reply.ok) throw new Error(await reply.text());
    return await reply.json();
  });
  await admin.reload();
  await admin
    .locator('#test-code option')
    .filter({ hasText: 'AdminTrial' })
    .waitFor({ state: 'attached' });
  await admin.selectOption('#test-map', { index: 1 });
  await admin.selectOption('#test-code', trialCode.id);
  await admin.locator('#test-form button[type=submit]').click();
  await admin.locator('#test-log').waitFor({ state: 'visible', timeout: 60000 });
  await admin.click('#test-replay');
  await admin.locator('#test-timeline').waitFor({ state: 'visible' });
  assert.ok((await admin.locator('#test-board td').count()) > 0);
  await admin.goto(base + '/admin/tournaments');
  await admin.selectOption('#banner-event', id);
  await admin.fill('#banner-title', 'Browser event banner');
  await admin
    .locator('#banner-file')
    .setInputFiles(
      fileURLToPath(
        new URL('../../frontend/public/assets/tournament-banner.webp', import.meta.url),
      ),
    );
  await admin.waitForFunction(() =>
    document.querySelector('#banner-preview').src.startsWith('data:image/webp'),
  );
  await admin.locator('#banner-form button[type=submit]').click();
  await admin.getByText('홈 배너를 게시했습니다.').waitFor();
  await admin.goto(base + '/');
  await admin.locator('#home-event-banner').getByText('Browser event banner').waitFor();
  assert.equal(await admin.locator('#home-event-link').getAttribute('href'), `/events/${id}`);
  assert.equal(await admin.locator('#home-event-image').isVisible(), true);

  const userContext = await browser.newContext();
  const user = await userContext.newPage();
  user.on('pageerror', (error) => errors.push(error.message));
  await user.goto(base + `/events/${id}`);
  await user.waitForURL('**/signin**');
  assert.equal(new URL(user.url()).searchParams.get('next'), `/events/${id}`);
  await user.selectOption('#identity', 'developer@company.test');
  await user.click('#authenticate');
  await user.waitForURL(base + `/events/${id}`);
  await user.locator('#event-name').getByText('Browser tournament').waitFor();
  assert.equal(await user.locator('#account-bar .admin-link').count(), 0);
  for (const page of ['/admin', '/admin/tournaments', `/admin/tournaments/${id}/maps/editor`]) {
    const response = await userContext.request.get(base + page, { maxRedirects: 0 });
    assert.equal(response.status(), 302);
    assert.equal(response.headers().location, '/errors/403');
  }
  assert.equal((await user.goto(eventUrl)).status(), 403);
  await user.waitForURL(base + '/errors/403');
  await user.getByRole('heading', { name: '관리자 권한이 필요합니다' }).waitFor();
  assert.equal(await user.locator('#settings-panel').count(), 0);
  await user.getByRole('link', { name: '홈으로', exact: true }).click();
  await user.waitForURL(base + '/');
  await user.locator('#home-shell').waitFor();
  assert.equal((await userContext.request.get(base + eventApi)).status(), 403);
  await user.goto(base + `/events/${id}`);

  const staleContext = await browser.newContext();
  const staleLogin = await staleContext.request.post(base + '/api/auth/mock', {
    data: { email: navigationAdmin },
  });
  assert.equal(staleLogin.status(), 200);
  const staleUser = (await staleLogin.json()).user;
  const stalePublic = await staleContext.newPage();
  await stalePublic.goto(base + `/events/${id}`);
  const staleLink = stalePublic.locator('#account-bar .admin-link');
  await staleLink.waitFor();
  const staleAdmin = await staleContext.newPage();
  await staleAdmin.goto(base + '/admin');
  await staleAdmin.bringToFront();
  await staleAdmin.locator('#refresh-users:enabled').waitFor();
  const rolePath = base + `/api/admin/users/${staleUser.id}`;
  const demote = await adminContext.request.put(rolePath, { data: { active: true, role: 'user' } });
  assert.equal(demote.status(), 200);
  await staleAdmin.waitForURL(base + '/errors/403', { timeout: 12000 });
  await staleAdmin.getByRole('heading', { name: '관리자 권한이 필요합니다' }).waitFor();
  assert.equal(await staleAdmin.locator('#user-management').count(), 0);
  await staleLink.click();
  await stalePublic.waitForURL(base + '/errors/403');
  await stalePublic.getByRole('heading', { name: '관리자 권한이 필요합니다' }).waitFor();

  const restore = await adminContext.request.put(rolePath, {
    data: { active: true, role: 'admin' },
  });
  assert.equal(restore.status(), 200);
  await staleAdmin.goto(base + '/admin');
  await staleAdmin.bringToFront();
  await staleAdmin.locator('#refresh-users:enabled').waitFor();
  assert.equal(
    (await staleContext.request.post(base + '/api/auth/logout', { data: {} })).status(),
    200,
  );
  await staleAdmin.waitForURL('**/errors/401?next=*', { timeout: 12000 });
  await staleAdmin.getByRole('heading', { name: '로그인이 필요합니다' }).waitFor();
  await staleAdmin.getByRole('link', { name: '로그인', exact: true }).click();
  await staleAdmin.waitForURL('**/signin**');
  assert.equal(new URL(staleAdmin.url()).searchParams.get('next'), '/admin');
  assert.equal((await staleContext.request.get(base + eventApi)).status(), 401);
  await staleAdmin.selectOption('#identity', 'developer@company.test');
  await staleAdmin.click('#authenticate');
  await staleAdmin.waitForURL(base + '/errors/403');
  await staleAdmin.getByRole('heading', { name: '관리자 권한이 필요합니다' }).waitFor();
  await staleContext.close();

  const saved = await user.evaluate(async () => {
    const response = await fetch('/api/algorithms?name=BrowserEntry&language=javascript', {
      method: 'POST',
      headers: { 'Content-Type': 'text/plain' },
      body: "module.exports=class{initialize(n,c){this.c=c;}getName(){return 'browser';}moveNext(m,p){let t=m.findIndex(v=>v>0);if(t<0)return -1;let x=p%this.c,tx=t%this.c;return x<tx?2:x>tx?0:p<t?3:1;}}",
    });
    if (!response.ok) throw new Error(await response.text());
    return await response.json();
  });
  await user.reload();
  await user
    .locator('#algorithm option')
    .filter({ hasText: 'BrowserEntry' })
    .waitFor({ state: 'attached' });
  await user.selectOption('#algorithm', saved.id);
  await user.click('#submit-code');
  await user.locator('#my-submission').getByText('BrowserEntry', { exact: false }).waitFor();
  user.once('dialog', (dialog) => dialog.accept());
  await user.click('#confirm-code');
  await user.getByText('출전 코드를 확정했습니다.').waitFor();
  assert.equal(await user.locator('#submit-form').isVisible(), false);
  assert.equal(await user.locator('#event-detail').getByText('Renamed browser map').count(), 0);

  // Populate additional frozen entrants in the isolated integration store.
  // The actual browser submission above supplies the verified source fixture.
  const eventFile = (eventId) =>
    join(app.directory, 'operations', 'tournaments', eventId.replaceAll('-', '') + '.json');
  const sourceRoot = join(app.directory, 'operations', 'tournament-sources');
  const original = JSON.parse(await readFile(eventFile(id), 'utf8'));
  const sample = original.plan.submissions[0];
  async function seedClosedEntrants(eventId, count, startNow) {
    const file = eventFile(eventId);
    const record = JSON.parse(await readFile(file, 'utf8'));
    const now = Date.now();
    const submitted = new Date(now - 120000).toISOString();
    for (let i = record.plan.entries.length; i < count; i++) {
      const entryId = randomUUID();
      const submissionId = randomUUID();
      record.plan.entries.push({ id: entryId, userId: randomUUID(), nickname: `Entrant ${i + 1}` });
      record.plan.submissions.push({
        ...sample,
        id: submissionId,
        entryId,
        algorithmId: randomUUID(),
        source: { ...sample.source, sourceKey: submissionId },
        submittedAt: submitted,
        submissionOrder: i + 1,
      });
      await copyFile(
        join(sourceRoot, sample.source.sourceKey + '.js'),
        join(sourceRoot, submissionId + '.js'),
      );
    }
    for (const submission of record.plan.submissions) submission.submittedAt = submitted;
    record.plan.submissionDeadline = new Date(now - 60000).toISOString();
    record.plan.startsAt = new Date(startNow ? now - 30000 : now + 3600000).toISOString();
    record.event.opensAt = new Date(now - 3600000).toISOString();
    record.event.published = true;
    record.event.closedAt = new Date(now).toISOString();
    record.confirmedEntries = Object.fromEntries(
      record.plan.entries.map((entry) => [entry.id, record.plan.submissionDeadline]),
    );
    for (const receipt of record.submissionReceipts) receipt.submission.submittedAt = submitted;
    record.revision++;
    record.eventRevision++;
    const temporary = file + '.fixture';
    await writeFile(temporary, JSON.stringify(record));
    await rename(temporary, file);
  }
  async function setupMaps(eventId, requirements) {
    await admin.evaluate(
      async ({ eventId, requirements, defaults }) => {
        const path = `/api/admin/tournaments/${eventId}`;
        const send = async (endpoint, method, body) => {
          const response = await fetch(endpoint, {
            method,
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(body),
          });
          if (!response.ok) throw new Error(await response.text());
          return await response.json();
        };
        const assignments = [];
        const values = [10, 30, 100, 200, 500];
        for (const [round, kind, count] of requirements) {
          for (let leg = 1; leg <= count; leg++) {
            let index = assignments.length;
            const tiles = Array(36).fill(0);
            for (const origin of [7, 14, 8]) {
              const x = origin % 6,
                y = Math.floor(origin / 6);
              const value = values[index % 5];
              index = Math.floor(index / 5);
              for (const mx of [x, 5 - x]) for (const my of [y, 5 - y]) tiles[my * 6 + mx] = value;
            }
            const { map } = await send(path + '/maps', 'POST', {
              name: `${round} ${kind} ${leg}`,
              description: '',
              columns: 6,
              rows: 6,
              tiles,
              settings: {
                ...defaults,
                actionMs: round === 'quarterfinal' && leg === 1 && kind === 'regular' ? 700 : 100,
                runningTimeMs: 10000,
                itemFirstMs: 10000,
              },
            });
            assignments.push({
              round,
              kind,
              leg,
              mapId: map.id,
              revision: map.revision,
              blackMatter: false,
              destroyWalls: false,
              seed: 123,
            });
          }
        }
        const detail = await (await fetch(path)).json();
        await send(path + '/schedule', 'PUT', { expectedRevision: detail.revision, assignments });
      },
      { eventId, requirements, defaults: DEFAULT_MAP_SETTINGS },
    );
  }
  const mainRequirements = [
    ['quarterfinal', 'regular', 2],
    ['quarterfinal', 'tiebreak', 2],
    ['semifinal', 'regular', 3],
    ['semifinal', 'tiebreak', 1],
    ['final', 'regular', 3],
    ['final', 'tiebreak', 1],
  ];
  await setupMaps(id, mainRequirements);
  await seedClosedEntrants(id, 8, true);
  await admin.goto(eventUrl);
  await admin.click('#bracket-preview');
  await admin.locator('#bracket-groups article').first().waitFor();
  assert.equal(await admin.locator('#bracket-groups article').count(), 4);
  const preview = await admin.locator('#bracket-groups .bracket-slots').allTextContents();
  // Separate player and spectator capacity under real HTTP connections.
  const accountFile = join(app.directory, 'operations', 'accounts', 'store.json');
  const accounts = JSON.parse(await readFile(accountFile, 'utf8'));
  const spectatorEmails = Array.from({ length: 8 }, (_, i) => `spectator-${i}@company.test`);
  for (const email of spectatorEmails)
    accounts.users.push({ id: randomUUID(), email, role: 'admin', active: true });
  await writeFile(accountFile + '.fixture', JSON.stringify(accounts));
  await rename(accountFile + '.fixture', accountFile);
  async function sessionCookie(client, email) {
    const login = await client('/api/auth/mock', {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ email }),
    });
    assert.equal(login.status, 200);
    return login.headers['set-cookie'].map((cookie) => cookie.split(';')[0]).join('; ');
  }
  const spectatorCookies = [];
  for (const email of spectatorEmails)
    spectatorCookies.push(await sessionCookie(app.client(), email));
  const ordinary = app.client();
  const ordinaryCookie = await sessionCookie(ordinary, 'tester@company.test');
  const ordinaryMaps = await ordinary('/api/maps');
  const ordinaryMatch = await ordinary('/api/matches', {
    method: 'POST',
    headers: {
      'content-type': 'text/plain',
      'x-coinhunter-options': JSON.stringify({
        mapId: ordinaryMaps.body.maps[0].id,
        dummyCount: 0,
        blackMatter: false,
        destroyWalls: false,
      }),
      'idempotency-key': randomUUID(),
    },
    body: "module.exports=class Player { initialize(){} getName(){return 'Capacity check';} moveNext(){return -1;} }",
  });
  assert.equal(ordinaryMatch.status, 201);
  admin.once('dialog', (dialog) => dialog.accept());
  await admin.click('#bracket-confirm');
  await admin.getByText('본선 대진을 확정했습니다.', { exact: true }).waitFor();
  assert.deepEqual(
    await admin.locator('#bracket-groups .bracket-slots').allTextContents(),
    preview,
  );
  assert.equal(await admin.locator('#bracket-confirm').isVisible(), false);
  assert.equal(
    await user.evaluate(
      async (eventApi) => (await fetch(eventApi + '/bracket/preview?seed=1')).status,
      eventApi,
    ),
    403,
  );

  const trialId = original.attempts.find((attempt) => attempt.purpose === 'test').executionId;
  assert.deepEqual(
    await user.evaluate(
      async ({ eventId, trialId }) => {
        const results = [];
        for (const suffix of ['', '/events', '/replay']) {
          results.push(
            (await fetch(`/api/tournaments/${eventId}/games/${trialId}${suffix}`)).status,
          );
        }
        return results;
      },
      { eventId: id, trialId },
    ),
    [404, 404, 404],
  );
  let liveGame;
  const liveLimit = Date.now() + 20000;
  while (Date.now() < liveLimit && !liveGame) {
    const listing = await user.evaluate(
      async (eventId) => (await fetch(`/api/tournaments/${eventId}/games?state=live`)).json(),
      id,
    );
    liveGame = listing.items[0];
    if (!liveGame) await new Promise((resolve) => setTimeout(resolve, 200));
  }
  assert.ok(liveGame, 'No official live game was listed');
  assert.ok(
    !JSON.stringify(liveGame).includes('mapId') && !JSON.stringify(liveGame).includes('sourceKey'),
  );
  const connections = [];
  try {
    async function stream(path, cookie) {
      const controller = new AbortController();
      connections.push(controller);
      return fetch(base + path, { headers: { cookie }, signal: controller.signal });
    }
    const spectatorPath = `/api/tournaments/${id}/games/${liveGame.executionId}/events`;
    const viewers = await Promise.all(
      spectatorCookies.flatMap((cookie) =>
        Array.from({ length: 4 }, () => stream(spectatorPath, cookie)),
      ),
    );
    assert.ok(
      viewers.every((response) => response.status === 200),
      'Could not fill the spectator connection pool',
    );
    const extraViewer = await stream(spectatorPath, ordinaryCookie);
    assert.equal(extraViewer.status, 429);
    const player = await stream(`/api/matches/${ordinaryMatch.body.id}/events`, ordinaryCookie);
    assert.equal(player.status, 200, 'Spectator capacity blocked an unrelated game');
  } finally {
    for (const controller of connections) controller.abort();
    await ordinary(`/api/matches/${ordinaryMatch.body.id}`, { method: 'DELETE' });
  }
  const liveUrl = base + `/events/${id}/games/${liveGame.executionId}`;
  await user.goto(liveUrl);
  await user.locator('#watch-board').waitFor({ state: 'visible', timeout: 20000 });
  assert.equal(await user.locator('#watch-mode').innerText(), '실시간');
  assert.equal(await user.locator('#replay-controls').isVisible(), false);
  const snapshot = await user.evaluate(
    async ({ eventId, executionId }) => {
      const controller = new AbortController();
      const deadline = setTimeout(() => controller.abort(), 15000);
      try {
        const response = await fetch(`/api/tournaments/${eventId}/games/${executionId}/events`, {
          signal: controller.signal,
        });
        if (!response.ok) throw new Error(await response.text());
        const reader = response.body.getReader();
        const decoder = new TextDecoder();
        let buffer = '';
        while (true) {
          const read = await reader.read();
          if (read.done) throw new Error('Live stream ended without a snapshot');
          buffer += decoder.decode(read.value, { stream: true });
          const records = buffer.split('\n\n');
          buffer = records.pop();
          for (const event of records) {
            if (event.startsWith('event: snapshot\n'))
              return JSON.parse(event.split('\ndata: ')[1]);
          }
        }
      } finally {
        clearTimeout(deadline);
        controller.abort();
      }
    },
    { eventId: id, executionId: liveGame.executionId },
  );
  assert.ok(['playing', 'hurryup', 'finished'].includes(snapshot.game.status));
  assert.deepEqual(Object.keys(snapshot).sort(), ['game', 'sequence']);
  assert.ok(snapshot.game.players.every((player) => !('stats' in player) && !('name' in player)));
  assert.equal(snapshot.game.mapId, undefined);
  await user.reload();
  await user.locator('#watch-board').waitFor({ state: 'visible', timeout: 20000 });

  // Run the complete eight-entrant main tournament through the real engine.
  // The preview, schedule, accepted game results and final champion are read
  // through their normal API and UI entry points.
  const mainLimit = Date.now() + 240000;
  let mainDetail;
  while (Date.now() < mainLimit) {
    mainDetail = await admin.evaluate(async (eventApi) => (await fetch(eventApi)).json(), eventApi);
    if (mainDetail.competition.main.mainCompletedAt) break;
    if (mainDetail.competition.reviewRequired) throw new Error('Main tournament requires review');
    await new Promise((resolve) => setTimeout(resolve, 1000));
  }
  assert.ok(
    mainDetail.competition.main.mainCompletedAt,
    'Actual eight-entrant tournament did not finish',
  );
  assert.equal(mainDetail.summary.status, 'completed');
  await admin.locator('#operation-panel summary').click();
  await admin.locator('#operation-rows tr').first().waitFor();
  assert.match(await admin.locator('#operation-summary').innerText(), /완료/);
  await admin.selectOption('#operation-section', 'history');
  await admin
    .locator('#operation-rows')
    .getByText(/결과 채택/)
    .first()
    .waitFor();
  assert.equal(
    await user.evaluate(
      async (eventId) => (await fetch(`/api/admin/tournaments/${eventId}/operations`)).status,
      id,
    ),
    403,
  );
  const mainRecord = JSON.parse(await readFile(eventFile(id), 'utf8'));
  assert.equal(mainRecord.decisions.length, 4);
  const mainAccepted = mainRecord.attempts.filter(
    (attempt) => attempt.state === 'accepted' && attempt.purpose === 'official',
  );
  assert.equal(new Set(mainAccepted.map((attempt) => attempt.fixtureId)).size, mainAccepted.length);
  const fixtureGroup = (fixtureId) =>
    mainRecord.plan.groups.find(
      (group) =>
        group.id === mainRecord.plan.fixtures.find((fixture) => fixture.id === fixtureId).groupId,
    );
  const roundOrder = (group) =>
    mainRecord.plan.rounds.find((round) => round.id === group.roundId).order;
  for (const attempt of mainAccepted) {
    const order = roundOrder(fixtureGroup(attempt.fixtureId));
    const previousDecisions = mainRecord.decisions.filter(
      (decision) =>
        roundOrder(mainRecord.plan.groups.find((group) => group.id === decision.groupId)) < order,
    );
    assert.ok(
      previousDecisions.every(
        (decision) => Date.parse(decision.decidedAt) <= Date.parse(attempt.reservedAt),
      ),
    );
  }
  await admin.click('#competition-refresh');
  await admin.getByText('결승 결과가 확정되어 대회가 종료되었습니다.', { exact: true }).waitFor();
  await user.goto(base + '/events/' + id);
  await user.locator('#main-summary-result').getByText('우승', { exact: false }).waitFor();
  await user.locator('#public-bracket .bracket-card').first().waitFor();
  assert.equal(await user.locator('#public-bracket .bracket-card').count(), 4);
  const completed = await user.evaluate(
    async (eventId) =>
      (await fetch(`/api/tournaments/${eventId}/games?state=completed&page=1`)).json(),
    id,
  );
  assert.equal(completed.pageSize, 10);
  assert.equal(completed.total, mainAccepted.length);
  assert.ok(completed.items.length <= 10);
  const final = mainRecord.plan.groups.find(
    (group) => mainRecord.plan.rounds.find((round) => round.id === group.roundId).kind === 'final',
  );
  const lastGame = mainAccepted.find(
    (attempt) =>
      mainRecord.decisions.find((decision) => decision.groupId === final.id).results.at(-1)
        .executionId === attempt.executionId,
  );
  assert.ok(lastGame, 'Final decision game was not recorded');
  const recheckStatus = async (page) =>
    page.evaluate(
      async ({ eventId, executionId }) => {
        const response = await fetch(`/api/admin/tournaments/${eventId}/operations/recheck`, {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ executionId, requestId: crypto.randomUUID() }),
        });
        return response.status;
      },
      { eventId: id, executionId: lastGame.executionId },
    );
  assert.equal(await recheckStatus(user), 403);
  assert.equal(await recheckStatus(admin), 409);
  const replayUrl = base + `/events/${id}/games/${lastGame.executionId}`;
  await user.goto(replayUrl);
  await user.locator('#watch-board').waitFor({ state: 'visible', timeout: 20000 });
  assert.equal(await user.locator('#watch-mode').innerText(), '리플레이');
  const firstPage = await user.evaluate(
    async ({ eventId, executionId }) =>
      (await fetch(`/api/tournaments/${eventId}/games/${executionId}/replay?offset=0`)).json(),
    { eventId: id, executionId: lastGame.executionId },
  );
  assert.ok(firstPage.totalFrames >= 2 && firstPage.frames.length <= 40);
  assert.equal(firstPage.frames[0].timeMs, 0);
  assert.ok(
    !JSON.stringify(firstPage).includes('sourceKey') &&
      !JSON.stringify(firstPage).includes('mapId') &&
      !JSON.stringify(firstPage).includes('"logs"'),
  );
  await user.click('#replay-end');
  const expectedScores = [...lastGame.result.players]
    .sort((a, b) => a.playerId - b.playerId)
    .map((p) => p.score);
  const deadline = Date.now() + 10000;
  let actualScores;
  while (Date.now() < deadline) {
    actualScores = await user
      .locator('#watch-scores .watch-player')
      .evaluateAll((cards) =>
        cards
          .sort((a, b) => Number(a.dataset.player) - Number(b.dataset.player))
          .map((card) => Number(card.querySelector('.watch-score').textContent.replace('점', ''))),
      );
    if (JSON.stringify(actualScores) === JSON.stringify(expectedScores)) break;
    await new Promise((resolve) => setTimeout(resolve, 200));
  }
  assert.deepEqual(actualScores, expectedScores);
  await user.click('#replay-start');
  await user.locator('#replay-current').getByText('0:00', { exact: true }).waitFor();
  const mid = Math.floor(firstPage.durationMs / 2);
  await user.locator('#replay-timeline').evaluate((slider, value) => {
    slider.value = String(value);
    slider.dispatchEvent(new Event('input'));
    slider.dispatchEvent(new Event('change'));
  }, mid);
  await user.waitForTimeout(300);
  await user.setViewportSize({ width: 390, height: 844 });
  assert.ok(
    await user
      .locator('#watch-board')
      .evaluate((canvas) => canvas.getBoundingClientRect().width <= innerWidth),
  );
  await user.goto(base + '/events/' + id);
  await user.locator('#public-bracket .bracket-card').first().waitFor();
  assert.ok(await user.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1));
  const direct = await browser.newPage();
  await direct.goto(replayUrl);
  await direct.waitForURL('**/signin**');
  assert.equal(new URL(direct.url()).searchParams.get('next'), new URL(replayUrl).pathname);
  await direct.selectOption('#identity', 'developer@company.test');
  await direct.click('#authenticate');
  await direct.waitForURL(replayUrl);
  await direct.locator('#watch-board').waitFor({ state: 'visible', timeout: 20000 });
  // A previously loaded replay must clear its board and official result when publication is revoked.
  async function publish(published) {
    await admin.evaluate(
      async ({ eventId, published }) => {
        const path = `/api/admin/tournaments/${eventId}`;
        const detail = await (await fetch(path)).json();
        const response = await fetch(path + '/publication', {
          method: 'PUT',
          headers: { 'content-type': 'application/json' },
          body: JSON.stringify({ published, expectedRevision: detail.revision }),
        });
        if (!response.ok) throw new Error(await response.text());
      },
      { eventId: id, published },
    );
  }
  await publish(false);
  try {
    await direct.locator('#watch-board').waitFor({ state: 'hidden', timeout: 10000 });
    assert.equal(await direct.locator('#watch-result').isVisible(), false);
    assert.equal(await direct.locator('#replay-controls').isVisible(), false);
    assert.equal(await direct.locator('#watch-final-scores .watch-player').count(), 0);
    await user
      .locator('#feedback')
      .getByText('대회를 찾을 수 없습니다.')
      .waitFor({ timeout: 20000 });
    assert.equal(await user.locator('#event-detail').isVisible(), false);
    assert.equal(await user.locator('#event-detail > *').count(), 0);
    assert.equal(await user.title(), '이벤트전 · Coin Hunter');
    assert.equal(await user.locator('#back-link').getAttribute('href'), '/events');
  } finally {
    await publish(true);
  }
  await direct.close();

  // Let the real coordinator launch the first qualifier batch. The full
  // 65-entrant ranking is covered with authoritative receipt fixtures in .NET.
  const qualifierId = randomUUID();
  await admin.evaluate(async (eventId) => {
    const now = Date.now();
    const path = '/api/admin/tournaments';
    const response = await fetch(path, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        id: eventId,
        expectedRevision: 0,
        name: 'Qualifier smoke',
        description: '',
        opensAt: new Date(now - 60000).toISOString(),
        submissionDeadline: new Date(now + 600000).toISOString(),
        startsAt: new Date(now + 3600000).toISOString(),
        capacity: null,
      }),
    });
    if (!response.ok) throw new Error(await response.text());
  }, qualifierId);
  await setupMaps(qualifierId, [
    ['qualifier', 'qualifier', 1],
    ['round16', 'regular', 1],
    ['round16', 'tiebreak', 16],
    ...mainRequirements.map(([round, kind, count]) => [
      round,
      kind,
      round === 'quarterfinal' && kind === 'tiebreak' ? 4 : count,
    ]),
  ]);
  await seedClosedEntrants(qualifierId, 65, true);
  await admin.goto(base + '/admin/tournaments/' + qualifierId);
  const limit = Date.now() + 60000;
  let qualifierDetail;
  while (Date.now() < limit) {
    qualifierDetail = await admin.evaluate(
      async (eventId) => (await fetch('/api/admin/tournaments/' + eventId)).json(),
      qualifierId,
    );
    if (qualifierDetail.competition.qualification.completed > 0) break;
    await new Promise((resolve) => setTimeout(resolve, 500));
  }
  assert.equal(qualifierDetail.competition.qualification.total, 65);
  assert.ok(
    qualifierDetail.competition.qualification.completed > 0,
    'Real qualifier never completed',
  );
  assert.ok(qualifierDetail.competition.qualification.active <= 4);
  assert.equal(qualifierDetail.competition.confirmation, null);
  assert.equal(await admin.locator('#bracket-preview').isVisible(), false);
  await user.goto(base + '/events/' + qualifierId);
  await user.locator('#qualification-list-rows tr').first().waitFor();
  assert.equal(await user.locator('#qualification-list-rows tr').count(), 10);
  assert.match(await user.locator('#qualification-summary-progress').innerText(), /65/);
  await user.click('#qualification-list-next');
  await user.locator('#qualification-list-page').getByText('2 / 7', { exact: true }).waitFor();
  assert.equal(await user.locator('#qualification-list-rows tr').count(), 10);
  assert.equal(await user.locator('#public-bracket').isVisible(), false);
  assert.equal((await user.locator('#live-games .spectator-game').count()) > 0, true);
  const beforeRestart = JSON.parse(await readFile(eventFile(qualifierId), 'utf8'));
  const completedBefore = beforeRestart.attempts.filter((attempt) => attempt.state === 'accepted');
  await admin.goto('about:blank');
  await app.stopHost(app.operations);
  app.operations = await app.launch('CoinHunter.Operations.Api', app.operations.port);
  const restartedAdmin = app.client();
  assert.equal(
    (
      await restartedAdmin('/api/auth/mock', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ email: 'admin@company.test' }),
      })
    ).status,
    200,
  );
  const restartLimit = Date.now() + 60000;
  let afterRestart;
  while (Date.now() < restartLimit) {
    afterRestart = JSON.parse(await readFile(eventFile(qualifierId), 'utf8'));
    if (
      afterRestart.attempts.filter((attempt) => attempt.state === 'accepted').length >
      completedBefore.length
    )
      break;
    await new Promise((resolve) => setTimeout(resolve, 500));
  }
  const acceptedAfter = afterRestart.attempts.filter((attempt) => attempt.state === 'accepted');
  assert.ok(
    acceptedAfter.length > completedBefore.length,
    'Qualification did not resume after Operations restart',
  );
  assert.equal(
    new Set(acceptedAfter.map((attempt) => attempt.fixtureId)).size,
    acceptedAfter.length,
  );
  for (const attempt of completedBefore)
    assert.deepEqual(
      acceptedAfter.find((current) => current.executionId === attempt.executionId)?.result,
      attempt.result,
    );
  for (const attempt of beforeRestart.attempts)
    assert.ok(afterRestart.attempts.some((current) => current.executionId === attempt.executionId));
  assert.deepEqual(errors, []);
  console.log(
    'Tournament browser smoke passed: full main tournament, live spectating, replay seek, mobile bracket, private trial exclusion, direct login return, qualification and Operations restart.',
  );
} finally {
  await browser?.close();
  await app.close();
}
