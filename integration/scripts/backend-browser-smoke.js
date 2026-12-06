import assert from 'node:assert/strict';
import { mkdir, readFile } from 'node:fs/promises';
import { resolve } from 'node:path';
import { chromium } from 'playwright-core';
import { launchSplit, request } from './backend-integration.js';

const app = await launchSplit();
const base = `http://127.0.0.1:${app.publicPort}`;
let browser;
try {
  browser = await chromium.launch({
    executablePath:
      process.env.COINHUNTER_BROWSER ||
      'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
    headless: true,
  });
  const page = await browser.newPage({ viewport: { width: 1440, height: 1000 } });
  const errors = [];
  page.on('pageerror', (error) => errors.push(error.message));
  const failedRequests = [];
  page.on('response', (response) => {
    if (response.status() >= 500) failedRequests.push(response.url() + ':' + response.status());
  });
  await page.goto(base + '/');
  await page.waitForURL('**/signin**');
  await page.locator('#authenticate:enabled').waitFor();
  await page.selectOption('#identity', 'admin@company.test');
  await page.click('#authenticate');
  await page.waitForURL(base + '/');
  await page.locator('.event-banner').waitFor();
  await page.locator('#profile-menu summary').click();
  await page.locator('#go-admin').waitFor({ state: 'visible' });
  assert.equal(await page.locator('.site-header').getByText('admin@company.test').count(), 0);
  await page.click('#edit-profile');
  await page.fill('#nickname', '코인탐험가');
  await page.locator('input[name="avatarId"][value="nyangtami"]').check();
  await page.click('#save-profile');
  await page.locator('#profile-name').filter({ hasText: '코인탐험가' }).waitFor();
  await page.reload();
  await page.locator('#profile-name').filter({ hasText: '코인탐험가' }).waitFor();
  await page.getByRole('link', { name: '대회 페이지' }).click();
  await page.locator('#workspace-title').filter({ hasText: '알고리즘 대회' }).waitFor();
  await page.locator('.brand').click();
  await page.locator('.event-banner').waitFor();
  await page.goto(base + '/editor');
  await page.locator('#workbench').waitFor({ state: 'visible' });
  const example = await (await page.request.get(base + '/api/example')).text();
  await page.locator('.cm-content').fill(example);
  await page.click('#validate');
  await page
    .locator('#validation-status')
    .filter({ hasText: /통과|오류가 없습니다/ })
    .waitFor({ timeout: 40000 });
  await page.click('#save');
  await page.fill('#name', 'split backend browser');
  await page.click('#confirm-save');
  await page.locator('#save-dialog').waitFor({ state: 'hidden' });
  await page
    .locator('#save-state')
    .filter({ hasText: /^저장됨$/ })
    .waitFor();
  await page
    .locator('#validation-status')
    .filter({ hasText: /저장됨.*검사 통과/ })
    .waitFor({ timeout: 40000 });
  await page.locator('.cm-content').fill('module.exports = ;');
  await page.click('#save');
  await page.click('#confirm-save');
  await page.locator('#save-dialog').waitFor({ state: 'hidden' });
  await page.locator('#validation-status[data-state="error"]').waitFor({ timeout: 40000 });
  await page
    .locator('#save-state')
    .filter({ hasText: /^저장됨$/ })
    .waitFor();
  assert.equal(
    await page.evaluate(() => {
      const event = new Event('beforeunload', { cancelable: true });
      window.dispatchEvent(event);
      return event.defaultPrevented;
    }),
    false,
  );
  assert.equal(await page.locator('.cm-content').innerText(), 'module.exports = ;');
  await page.locator('.cm-content').fill(example);
  await page.click('#save');
  await page.click('#confirm-save');
  await page.locator('#save-dialog').waitFor({ state: 'hidden' });
  await page
    .locator('#validation-status')
    .filter({ hasText: /저장됨.*검사 통과/ })
    .waitFor({ timeout: 40000 });
  assert.equal(
    await page.evaluate(() => {
      const event = new Event('beforeunload', { cancelable: true });
      window.dispatchEvent(event);
      return event.defaultPrevented;
    }),
    false,
  );
  await page.click('#testing-view');
  const frame = page.frameLocator('#game');
  await frame.locator('#map-select option').first().waitFor({ state: 'attached' });
  assert.equal(await frame.locator('#file-step').isVisible(), false);
  await frame.locator('#start-button:enabled').waitFor();
  const created = page.waitForResponse(
    (response) =>
      response.url().endsWith('/api/matches/prepare') && response.request().method() === 'POST',
  );
  await frame.locator('#start-button').click();
  const response = await created;
  assert.equal(response.status(), 201, await response.text());
  await frame.locator('#test-score').waitFor({ state: 'visible' });
  await frame.locator('#stop-button').waitFor({ state: 'visible' });
  const matchId = (await response.json()).id;
  assert.equal((await page.request.delete(base + '/api/matches/' + matchId)).status(), 200);
  await page.click('#back-to-editor');
  await page.goto(base + '/admin/maps/editor');
  await page.fill('#columns', '4');
  await page.fill('#rows', '4');
  await page.click('#create-map button[type="submit"]');
  await page.locator('.map-cell[data-index="5"]').click();
  await page.click('#save-map');
  await page.fill('#map-name', 'split browser map');
  await page.click('#confirm-save');
  await page.locator('#save-dialog').waitFor({ state: 'hidden' });
  await page.click('#publish-map');
  await page.click('#confirm-publish');
  await page.locator('#publish-dialog').waitFor({ state: 'hidden' });
  assert.match(await page.locator('#publication-state').textContent(), /노출 중/);
  const maps = (await (await page.request.get(base + '/api/maps')).json()).maps;
  const custom = maps.find((map) => map.name === 'split browser map');
  assert.ok(custom);
  await page.goto(base + '/game');
  await page.locator('#map-select option').first().waitFor({ state: 'attached' });
  await page.setInputFiles('#algorithm-file', {
    name: 'nearest-coin.js',
    mimeType: 'text/plain',
    buffer: Buffer.from(example),
  });
  await page.click('#file-next');
  await page.locator('#settings-step').waitFor({ state: 'visible' });
  await page.selectOption('#map-select', custom.id);
  await page.click('#settings-next');
  await page.click('#position-next');
  let releasePreparation;
  const preparationGate = new Promise((resolve) => (releasePreparation = resolve));
  const holdPreparation = async (route) => {
    await preparationGate;
    await route.continue();
  };
  await page.route('**/api/matches/prepare', holdPreparation);
  const prepared = page.waitForResponse(
    (item) => item.url().endsWith('/api/matches/prepare') && item.request().method() === 'POST',
  );
  const started = page.waitForResponse(
    (item) =>
      /\/api\/matches\/[^/]+\/start$/.test(item.url()) && item.request().method() === 'POST',
  );
  await page.click('#start-button');
  try {
    await page.locator('#match-loading').waitFor();
    assert.equal(await page.locator('#start-countdown').isVisible(), false);
  } finally {
    releasePreparation();
  }
  const preparedResponse = await prepared;
  assert.equal(preparedResponse.status(), 201, await preparedResponse.text());
  const { id, state } = await preparedResponse.json();
  assert.equal(state, 'prepared');
  await page.locator('#countdown-number').filter({ hasText: /^2$/ }).waitFor();
  const waiting = await request(app.execution.port, `/internal/v1/matches/${id}`, {
    headers: { authorization: `Bearer ${app.key}` },
  });
  assert.equal(waiting.body.state, 'prepared', 'Reconciliation must leave the engine waiting');
  assert.equal(waiting.body.snapshot, null, 'No game turn may run during countdown');
  await page
    .locator('#countdown-number')
    .filter({ hasText: /^시작!$/ })
    .waitFor();
  const startResponse = await started;
  assert.equal(startResponse.status(), 200, await startResponse.text());
  await page.locator('#stop-button').waitFor({ state: 'visible' });
  await page.locator('#scoreboard').waitFor({ state: 'visible' });
  for (const width of [1440, 768, 390]) {
    await page.setViewportSize({ width, height: 1000 });
    assert.equal(
      await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1),
      true,
      `No horizontal overflow at ${width}`,
    );
  }
  await page.request.delete(base + '/api/matches/' + id);
  await page.locator('#result-podium').waitFor({ state: 'visible', timeout: 15000 });
  await mkdir('artifacts', { recursive: true });
  await page.screenshot({ path: 'artifacts/backend-browser-results.png', fullPage: true });
  await page.setViewportSize({ width: 1440, height: 980 });
  await page.goto(base + '/');
  await page.locator('#recent-codes').getByText('split backend browser').waitFor();
  const matchLink = page.locator(`#sidebar-history a[href="#history/${id}"]`);
  await matchLink.waitFor();
  await page.screenshot({ path: 'artifacts/home-workspace-desktop.png', fullPage: true });
  await page.click('#nav-codes');
  await page
    .locator('#workspace-title')
    .filter({ hasText: /^내 코드$/ })
    .waitFor();
  const toggle = page.locator('[aria-controls="sidebar-codes"]');
  await toggle.click();
  assert.equal(await page.locator('#sidebar-codes').isVisible(), false);
  assert.equal(new URL(page.url()).hash, '#codes');
  assert.equal(await page.locator('#workspace-body').getByText('split backend browser').count(), 1);
  await toggle.click();
  await page.locator('#sidebar-codes').getByRole('link', { name: 'split backend browser' }).click();
  await page.locator('#document-title').filter({ hasText: 'split backend browser' }).waitFor();
  await page.goto(base + '/#history');
  await page
    .locator('#workspace-title')
    .filter({ hasText: /^게임 기록$/ })
    .waitFor();
  await page.locator(`#workspace-body a[href="#history/${id}"]`).last().click();
  await page.locator('#workspace-title').filter({ hasText: '경기 결과' }).waitFor();
  await page.getByText('턴별 로그', { exact: true }).click();
  await page.locator('.detail-log').waitFor();
  assert.match(await page.locator('.detail-log').textContent(), /"seq"/);
  await page.getByRole('link', { name: '이전 코드와 대결' }).click();
  await page
    .locator(`#history-select option[value="${id}"]:checked`)
    .waitFor({ state: 'attached' });
  assert.equal(await page.locator('#match-mode').inputValue(), 'duel');
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto(base + '/');
  await page.locator('.event-banner').waitFor();
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  await page.screenshot({ path: 'artifacts/home-workspace-mobile.png', fullPage: true });
  assert.deepEqual(errors, []);
  assert.deepEqual(failedRequests, []);
  console.log(
    'PASS split browser: profile, home, code navigation, editor, test iframe, map publication, game, record logs and historical duel.',
  );
} finally {
  await browser?.close();
  await app.close();
}
