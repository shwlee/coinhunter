import assert from 'node:assert/strict';
import { chromium } from 'playwright-core';
import { fileURLToPath } from 'node:url';
import { launchSplit } from './backend-integration.js';
import { DEFAULT_MAP_SETTINGS } from '../../backend/node/src/game/maps.js';

const app = await launchSplit();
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
  await admin.goto(base + '/admin/tournaments');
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
  await admin.locator('.map-heading a').click();
  await admin.waitForURL(eventUrl);
  await admin.locator('#private-maps').getByText('Private browser map').waitFor();
  const regular = admin.locator(
    '#schedule-rows tr[data-round="round16"][data-kind="regular"] select.assigned-map',
  );
  await regular.selectOption({ index: 1 });
  await admin.locator('#schedule-form button[type=submit]').click();
  await admin.getByText('차전별 맵 배정을 저장했습니다.').waitFor();
  await admin.click('#publish');
  await admin.getByText('대회를 게시했습니다.').waitFor();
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
  const saved = await user.evaluate(async () => {
    const response = await fetch('/api/algorithms?name=BrowserEntry&language=javascript', {
      method: 'POST',
      headers: { 'Content-Type': 'text/plain' },
      body: "module.exports=class{initialize(){}getName(){return 'browser';}moveNext(){return -1;}}",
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
  assert.equal(await user.locator('#event-detail').getByText('Private browser map').count(), 0);
  assert.deepEqual(errors, []);
  console.log(
    'Tournament browser smoke passed: administrator event/map editor, trial replay, custom banner, direct-login return, submission and confirmation.',
  );
} finally {
  await browser?.close();
  await app.close();
}
