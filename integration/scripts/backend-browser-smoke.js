import assert from 'node:assert/strict';
import { access, mkdir, readFile } from 'node:fs/promises';
import { resolve } from 'node:path';
import { chromium } from 'playwright-core';
import { launchSplit, request } from './backend-integration.js';

const usePostgres = process.argv.includes('--postgresql');
const mixedDuel = process.argv.includes('--mixed-duel');
const postgres = usePostgres ? process.env.COINHUNTER_TEST_POSTGRESQL : '';
if (usePostgres && !postgres)
  throw new Error('Set COINHUNTER_TEST_POSTGRESQL to a disposable browser test database.');
const app = await launchSplit({ postgres });
const base = `http://127.0.0.1:${app.publicPort}`;
async function assertMatchSourcesRemoved(id) {
  const gameDirectory = resolve(app.directory, 'execution', 'games', id);
  const { participants } = JSON.parse(
    await readFile(resolve(gameDirectory, 'request.json'), 'utf8'),
  );
  for (const { source } of participants) {
    const filename = source.sourceKey + '.js';
    await assert.rejects(access(resolve(gameDirectory, 'sources', filename)), { code: 'ENOENT' });
    await assert.rejects(access(resolve(app.directory, 'exchange', filename)), { code: 'ENOENT' });
  }
  await assert.rejects(access(resolve(gameDirectory, 'csharp-runners.private.json')), {
    code: 'ENOENT',
  });
}
let browser;
try {
  browser = await chromium.launch({
    executablePath:
      process.env.COINHUNTER_BROWSER ||
      'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
    headless: true,
  });
  const context = await browser.newContext({
    viewport: { width: 1440, height: 1000 },
    reducedMotion: 'no-preference',
  });
  const page = await context.newPage();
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
  await page.click('#go-editor');
  await page.locator('#new-dialog').waitFor({ state: 'visible' });
  await page.fill('#new-name', '취소한 홈 코드');
  await page.click('#cancel-new');
  assert.equal(page.url(), base + '/');
  await page.click('#go-editor');
  assert.equal(await page.locator('#new-name').inputValue(), '');
  await page.selectOption('#new-language', 'javascript');
  await page.fill('#new-name', '홈 새 코드 & 테스트 #1');
  await page.click('#confirm-new');
  await page.waitForURL(/\/editor\?algorithmId=[a-f0-9-]+$/);
  await page.locator('#workbench').waitFor({ state: 'visible' });
  const homeAlgorithmId = new URL(page.url()).searchParams.get('algorithmId');
  assert.equal(await page.locator('#document-title').textContent(), '홈 새 코드 & 테스트 #1');
  assert.equal(await page.locator('#algorithm-language').textContent(), 'JavaScript');
  const starterSource = await page.locator('#code').inputValue();
  assert.match(starterSource, /getName\(\) \{\s*return '새 알고리즘';/);
  assert.match(starterSource, /moveNext\(map, myPosition, items\) \{\s*return -1;/);
  assert.equal(await page.locator('#save-state').textContent(), '저장됨');
  await page
    .locator('#validation-status[data-state="success"]')
    .filter({ hasText: /저장됨.*검사 통과/ })
    .waitFor({ timeout: 40000 });
  const savedSource = await page.request.get(base + `/api/algorithms/${homeAlgorithmId}/source`);
  assert.equal(savedSource.status(), 200);
  assert.equal(await savedSource.text(), starterSource);

  const modified = starterSource + '\n// unsaved browser back check';
  await page.locator('.cm-content').fill(modified);
  const firstBackWarning = page.waitForEvent('dialog');
  await page.evaluate(() => setTimeout(() => history.back(), 0));
  const cancelledBack = await firstBackWarning;
  assert.equal(cancelledBack.type(), 'beforeunload');
  await cancelledBack.dismiss();
  assert.equal(new URL(page.url()).searchParams.get('algorithmId'), homeAlgorithmId);
  assert.equal(await page.locator('#code').inputValue(), modified);

  const secondBackWarning = page.waitForEvent('dialog');
  await page.evaluate(() => setTimeout(() => history.back(), 0));
  const confirmedBack = await secondBackWarning;
  assert.equal(confirmedBack.type(), 'beforeunload');
  await confirmedBack.accept();
  await page.waitForURL(base + '/');
  await page
    .locator('#recent-codes')
    .getByRole('link', { name: /홈 새 코드/ })
    .click();
  await page.locator('#workbench').waitFor({ state: 'visible' });
  assert.equal(new URL(page.url()).searchParams.get('algorithmId'), homeAlgorithmId);
  assert.equal(await page.locator('#code').inputValue(), starterSource);

  await page.click('#new');
  assert.equal(await page.locator('#new-language').inputValue(), 'javascript');
  await page.fill('#new-name', '초기 코드 이름');
  await page.click('#confirm-new');
  await page.locator('#new-dialog').waitFor({ state: 'hidden' });
  const workbenchAlgorithmId = new URL(page.url()).searchParams.get('algorithmId');
  assert.ok(workbenchAlgorithmId && workbenchAlgorithmId !== homeAlgorithmId);
  assert.equal(await page.locator('#document-title').textContent(), '초기 코드 이름');
  assert.equal(await page.locator('#save-state').textContent(), '저장됨');
  assert.equal(await page.locator('#document-name-changed').isVisible(), false);
  assert.equal(await page.locator('#algorithm-language').textContent(), 'JavaScript');
  assert.equal(await page.locator('select#algorithm-language').count(), 0);
  await page.click('#new');
  await page.fill('#new-name', '취소한 이름');
  await page.click('#cancel-new');
  assert.equal(await page.locator('#document-title').textContent(), '초기 코드 이름');
  const example = await (await page.request.get(base + '/api/example')).text();
  await page.locator('.cm-content').fill(example);
  await page.click('#document-title');
  await page.fill('#rename-name', '편집한 코드 이름');
  await page.click('#validate');
  await page.locator('#rename-name').waitFor({ state: 'hidden' });
  assert.equal(await page.locator('#document-title').textContent(), '편집한 코드 이름');
  assert.equal(await page.locator('#document-name-changed').isVisible(), true);
  assert.equal(await page.locator('#code').inputValue(), example);
  await page
    .locator('#validation-status')
    .filter({ hasText: /통과|오류가 없습니다/ })
    .waitFor({ timeout: 40000 });
  await page.click('#save');
  assert.equal(await page.locator('#name').inputValue(), '편집한 코드 이름');
  assert.equal(await page.locator('input[value="overwrite"]').isChecked(), true);
  await page.fill('#name', 'split backend browser');
  await page.click('#confirm-save');
  await page.locator('#save-dialog').waitFor({ state: 'hidden' });
  assert.equal(new URL(page.url()).searchParams.get('algorithmId'), workbenchAlgorithmId);
  assert.equal(await page.locator('#document-title').textContent(), 'split backend browser');
  assert.equal(await page.locator('#document-name-changed').isVisible(), false);
  await page
    .locator('#save-state')
    .filter({ hasText: /^저장됨$/ })
    .waitFor();
  await page
    .locator('#validation-status')
    .filter({ hasText: /저장됨.*검사 통과/ })
    .waitFor({ timeout: 40000 });
  const algorithmUrl = `${base}/api/algorithms/${workbenchAlgorithmId}`;
  const beforeInvalidSave = await (await page.request.get(algorithmUrl)).json();
  await page.locator('.cm-content').fill('module.exports = ;');
  await page.click('#save');
  await page.click('#confirm-save');
  await page
    .locator('#save-dialog #save-error')
    .filter({ hasText: /코드를 저장하지 못했습니다/ })
    .waitFor();
  assert.deepEqual(await (await page.request.get(algorithmUrl)).json(), beforeInvalidSave);
  await page.click('#cancel-save');
  await page.locator('#validation-status[data-state="error"]').waitFor();
  assert.match(await page.locator('#validation-report').inputValue(), /검사 단계/);
  assert.equal(
    await page.evaluate(() => {
      const event = new Event('beforeunload', { cancelable: true });
      window.dispatchEvent(event);
      return event.defaultPrevented;
    }),
    true,
  );
  assert.equal(await page.locator('.cm-content').innerText(), 'module.exports = ;');
  await page.locator('.cm-content').fill(example);
  await page.click('#save');
  await page.click('#confirm-save');
  await page.locator('#save-dialog').waitFor({ state: 'hidden' });
  const repaired = await (await page.request.get(algorithmUrl)).json();
  assert.equal(repaired.revision, beforeInvalidSave.revision + 1);
  assert.equal(repaired.validation.state, 'passed');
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
  await page.setViewportSize({ width: 390, height: 900 });
  assert.equal(await page.locator('#back-to-editor').isVisible(), true);
  const testBack = frame.getByRole('button', { name: /편집으로 돌아가기/ });
  const backBox = await testBack.boundingBox();
  const startBox = await frame.locator('#start-button').boundingBox();
  assert.ok(backBox && startBox);
  assert.ok(backBox.x + backBox.width <= startBox.x);
  assert.ok(Math.abs(backBox.y + backBox.height / 2 - startBox.y - startBox.height / 2) < 1);
  await testBack.click();
  await page.locator('#code-editor').waitFor({ state: 'visible' });
  assert.equal(await page.locator('#code').inputValue(), example);
  await page.setViewportSize({ width: 1440, height: 1000 });
  await page.click('#testing-view');
  await frame.locator('#start-button:enabled').waitFor();
  const created = page.waitForResponse(
    (response) =>
      response.url().endsWith('/api/matches/prepare') && response.request().method() === 'POST',
  );
  await frame.locator('#start-button').click();
  const response = await created;
  assert.equal(response.status(), 201, await response.text());
  assert.equal(response.request().postData(), example);
  await frame.locator('#test-score').waitFor({ state: 'visible' });
  await frame.locator('#stop-button').waitFor({ state: 'visible' });
  const matchId = (await response.json()).id;
  assert.equal((await page.request.delete(base + '/api/matches/' + matchId)).status(), 200);
  await page.click('#back-to-editor');
  await page.locator('#code-editor').waitFor({ state: 'visible' });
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
  const removedResponse = await page.request.post(base + '/api/algorithms', {
    data: { name: '다른 탭에서 삭제한 코드', source: example },
  });
  assert.equal(removedResponse.status(), 201, await removedResponse.text());
  const removedCode = await removedResponse.json();
  async function assertCenteredPreparation() {
    assert.equal(await page.locator('#match-logs').boundingBox(), null);
    assert.ok(
      await page.locator('#arena-overlay').evaluate((overlay) => {
        const bounds = overlay.getBoundingClientRect();
        return (
          Math.abs(bounds.left + bounds.width / 2 - document.documentElement.clientWidth / 2) < 1
        );
      }),
      'The preparation screen is centered and has no ranking column',
    );
  }
  async function assertSetupStage(name, completed) {
    assert.equal(
      await page.locator('#setup-progress [aria-current="step"]').getAttribute('id'),
      `${name}-progress`,
    );
    assert.equal(
      await page.locator('#setup-progress .setup-step-check:visible').count(),
      completed,
    );
  }
  const backgroundData = /\/api\/(maps|languages|history)(?:\?|$)/;
  let releaseBackgroundData;
  const backgroundGate = new Promise((resolve) => (releaseBackgroundData = resolve));
  const holdBackgroundData = async (route) => {
    await backgroundGate;
    await route.continue();
  };
  await page.route(backgroundData, holdBackgroundData);
  try {
    await page.goto(base + '/game', { waitUntil: 'commit' });
    await page.getByRole('button', { name: '내 코드 불러오기' }).waitFor({ timeout: 8000 });
    assert.equal(await page.getByRole('button', { name: '로컬에서 불러오기' }).isVisible(), true);
    assert.equal(await page.locator('#map-select option').count(), 0);
    assert.deepEqual(await page.locator('#setup-progress li > span:last-child').allTextContents(), [
      '알고리즘',
      '경기 설정',
      '캐릭터',
      '시작 위치',
      '게임 시작',
    ]);
    assert.equal(await page.locator('#setup-progress li svg:visible').count(), 5);
    await assertSetupStage('file', 0);
    assert.equal(await page.locator('#arena-message strong').innerText(), '알고리즘을 선택하세요');
    assert.equal(await page.locator('#arena-heading').isHidden(), true);
    await assertCenteredPreparation();
  } finally {
    releaseBackgroundData();
    await page.unroute(backgroundData, holdBackgroundData);
  }
  await page.locator('#map-select option').first().waitFor({ state: 'attached' });
  assert.equal(await page.locator('#rank-panel').isHidden(), true);
  assert.equal(await page.locator('#arena-title').isHidden(), true);
  assert.equal(await page.locator('#timer').isHidden(), true);
  assert.equal(await page.locator('#saved-current').isDisabled(), true);
  const chooser = page.waitForEvent('filechooser');
  await page.getByRole('button', { name: '로컬에서 불러오기' }).click();
  await (
    await chooser
  ).setFiles({
    name: 'local-selection.js',
    mimeType: 'text/javascript',
    buffer: Buffer.from(example),
  });
  await page.locator('#file-label').filter({ hasText: 'local-selection.js' }).waitFor();
  assert.equal(await page.locator('#saved-current').isHidden(), true);
  assert.equal(await page.locator('#choose-local-code').getAttribute('aria-pressed'), 'true');
  const savedDialog = page.getByRole('dialog', { name: '내 코드 불러오기' });
  const applySavedCode = savedDialog.getByRole('button', { name: '불러오기', exact: true });
  async function openSavedCode() {
    await page.getByRole('button', { name: '내 코드 불러오기' }).click();
    await savedDialog.locator('#saved-current:enabled').waitFor({ state: 'visible' });
  }
  await openSavedCode();
  assert.equal(await applySavedCode.isDisabled(), true);
  await page.setViewportSize({ width: 320, height: 850 });
  assert.ok(
    await savedDialog.evaluate((dialog) => {
      const bounds = dialog.getBoundingClientRect();
      return bounds.left >= 0 && bounds.right <= innerWidth;
    }),
  );
  await page.setViewportSize({ width: 1440, height: 1000 });
  await page.selectOption('#saved-current', homeAlgorithmId);
  await page.keyboard.press('Escape');
  await savedDialog.waitFor({ state: 'hidden' });
  assert.equal(await page.locator('#file-label').innerText(), 'local-selection.js');
  assert.equal(await page.locator('#choose-local-code').getAttribute('aria-pressed'), 'true');

  await openSavedCode();
  async function advanceToStart() {
    await page.click('#file-next');
    await page.locator('#settings-step').waitFor({ state: 'visible' });
    await assertCenteredPreparation();
    await assertSetupStage('settings', 1);
    assert.equal(await page.locator('#arena-heading').isHidden(), true);
    await page.selectOption('#map-select', custom.id);
    const setupBounds = () =>
      page.evaluate(() =>
        ['#arena', '.canvas-wrap', '#setup-form'].map((selector) => {
          const { y, width, height } = document.querySelector(selector).getBoundingClientRect();
          return { top: y + scrollY, width, height };
        }),
      );
    const settingsBounds = await setupBounds();
    await page.click('#settings-next');
    await assertCenteredPreparation();
    await assertSetupStage('character', 2);
    assert.equal(await page.locator('#arena-title').innerText(), custom.name);
    assert.equal(await page.locator('#timer').isVisible(), true);
    assert.deepEqual(await setupBounds(), settingsBounds, 'Showing the map keeps the layout fixed');
    await page.click('#position-next');
    await assertCenteredPreparation();
    await assertSetupStage('position', 3);
  }
  await page.selectOption('#saved-current', homeAlgorithmId);
  await applySavedCode.click();
  await savedDialog.waitFor({ state: 'hidden' });
  assert.equal(await page.locator('#algorithm-file').isDisabled(), true);
  assert.equal(await page.locator('#choose-local-code').getAttribute('aria-pressed'), 'false');
  await advanceToStart();
  assert.equal(
    (await page.request.delete(base + `/api/algorithms/${homeAlgorithmId}?revision=1`)).status(),
    200,
  );
  const unavailable = page.waitForResponse(
    (item) => item.url().endsWith('/api/matches/prepare') && item.status() === 404,
  );
  await page.click('#start-button');
  assert.equal((await (await unavailable).json()).code, 'match_algorithm_unavailable');
  await page.locator('#file-step').waitFor({ state: 'visible' });
  await assertSetupStage('file', 0);
  await page
    .locator('#file-validation.error')
    .filter({ hasText: '다른 코드를 선택하세요' })
    .waitFor();
  await page
    .locator(`#saved-current option[value="${homeAlgorithmId}"]`)
    .waitFor({ state: 'detached' });

  await openSavedCode();
  await page.selectOption('#saved-current', removedCode.id);
  assert.equal(
    (await page.request.delete(base + `/api/algorithms/${removedCode.id}?revision=1`)).status(),
    200,
  );
  const removedSource = page.waitForResponse(
    (item) =>
      item.url().endsWith(`/api/algorithms/${removedCode.id}/source`) && item.status() === 404,
  );
  await applySavedCode.click();
  await removedSource;
  await page
    .locator(`#saved-current option[value="${removedCode.id}"]`)
    .waitFor({ state: 'detached' });
  await page
    .locator('#saved-code-status.error')
    .filter({ hasText: '다른 코드를 선택하세요' })
    .waitFor();
  assert.equal(await page.locator('#saved-current').inputValue(), '');
  assert.equal(await page.locator('#file-next').isDisabled(), true);

  const codeUrl = base + `/api/algorithms/${workbenchAlgorithmId}`;
  const currentAlgorithm = await (await page.request.get(codeUrl + '?metadata=1')).json();
  await page.selectOption('#saved-current', workbenchAlgorithmId);
  await applySavedCode.click();
  await savedDialog.waitFor({ state: 'hidden' });
  await openSavedCode();
  const revisedSource = example + '\n// refreshed for gameplay';
  const revised = await page.request.put(codeUrl, {
    data: {
      name: currentAlgorithm.name,
      revision: currentAlgorithm.revision,
      source: revisedSource,
    },
  });
  assert.equal(revised.status(), 200, await revised.text());
  const matchAlgorithm = await revised.json();
  const reloaded = page.waitForResponse(
    (item) => item.url() === codeUrl + '/source' && item.status() === 200,
  );
  await page.click('#refresh-library');
  assert.equal(await (await reloaded).text(), revisedSource);
  await savedDialog.getByRole('button', { name: '닫기' }).click();
  await savedDialog.waitFor({ state: 'hidden' });
  const validation = page.waitForRequest((item) => item.url().includes('/api/game/validate?'));
  await advanceToStart();
  assert.equal((await validation).postData(), revisedSource);
  const preparePath = '**/api/matches/prepare';
  const startPath = /\/api\/matches\/[^/]+\/start$/;
  let releaseCancelled;
  const cancelledGate = new Promise((resolve) => (releaseCancelled = resolve));
  let sentPreparation;
  let preparationFailed;
  const serverPrepared = new Promise((resolve, reject) => {
    sentPreparation = resolve;
    preparationFailed = reject;
  });
  const holdPreparedResponse = async (route) => {
    try {
      const response = await route.fetch();
      sentPreparation(response);
      await cancelledGate;
    } catch (error) {
      preparationFailed(error);
    } finally {
      await route.abort().catch(() => {});
    }
  };
  const unexpectedStarts = [];
  const observeStart = (item) => {
    if (startPath.test(item.url())) unexpectedStarts.push(item.url());
  };
  page.on('request', observeStart);
  await page.route(preparePath, holdPreparedResponse);
  try {
    await page.click('#start-button');
    const response = await serverPrepared;
    assert.equal(response.status(), 201, await response.text());
    const { id: cancelledMatchId } = await response.json();
    const cancelled = page.waitForResponse(/\/api\/matches\/prepare\/[a-f0-9-]+$/);
    await page.locator('#cancel-preparation').click();
    assert.equal((await cancelled).status(), 200);
    await page.locator('#start-button:enabled').waitFor();
    await assertSetupStage('position', 3);
    assert.equal(await page.locator('#start-countdown').isHidden(), true);
    assert.equal(await page.locator('#error-message').textContent(), '');
    const stopped = await request(app.execution.port, `/internal/v1/matches/${cancelledMatchId}`, {
      headers: { authorization: `Bearer ${app.key}` },
    });
    assert.equal(stopped.body.state, 'closed');
    assert.equal(stopped.body.snapshot.game.reason, 'user-stopped');
    assert.ok(
      stopped.body.snapshot.game.players.every((player) => player.stats.algorithmCalls === 0),
      'Cancelled preparation must run no game turns',
    );
    assert.deepEqual(unexpectedStarts, []);
    await assertMatchSourcesRemoved(cancelledMatchId);
  } finally {
    releaseCancelled();
    await page.unroute(preparePath, holdPreparedResponse);
    page.off('request', observeStart);
  }

  let releasePreparation;
  const preparationGate = new Promise((resolve) => (releasePreparation = resolve));
  const holdPreparation = async (route) => {
    await preparationGate;
    await route.continue();
  };
  await page.route(preparePath, holdPreparation);
  let releaseStart;
  const startGate = new Promise((resolve) => (releaseStart = resolve));
  await page.route(startPath, async (route) => {
    await startGate;
    await route.continue();
  });
  const prepared = page.waitForResponse(
    (item) => item.url().endsWith('/api/matches/prepare') && item.request().method() === 'POST',
  );
  const startRequested = page.waitForRequest(startPath);
  const started = page.waitForResponse(startPath);
  assert.equal(await page.locator('#test-editor-back').isVisible(), false);
  const progressBounds = () =>
    page.locator('#setup-progress').evaluate((progress) => {
      const { x, y, width, height } = progress.getBoundingClientRect();
      return { x: x + scrollX, y: y + scrollY, width, height };
    });
  const positionProgress = await progressBounds();
  await page.click('#start-button');
  try {
    await page.locator('#match-loading').waitFor();
    await assertCenteredPreparation();
    await assertSetupStage('start', 4);
    assert.deepEqual(await progressBounds(), positionProgress);
    assert.equal(await page.locator('#start-countdown').isVisible(), false);
  } finally {
    releasePreparation();
  }
  const preparedResponse = await prepared;
  assert.equal(preparedResponse.status(), 201, await preparedResponse.text());
  const matchInput = preparedResponse.request().postDataJSON();
  assert.equal(matchInput.algorithmId, workbenchAlgorithmId);
  assert.equal(matchInput.algorithmRevision, matchAlgorithm.revision);
  assert.equal(Object.hasOwn(matchInput, 'source'), false);
  const { id, state, players } = await preparedResponse.json();
  assert.equal(state, 'prepared');
  await page.locator('#countdown-number').filter({ hasText: /^3$/ }).waitFor();
  assert.equal(await page.locator('#setup-progress').isHidden(), true);
  assert.equal(await page.locator('#cancel-preparation').isHidden(), true);
  assert.equal(await page.locator('#rank-panel').isVisible(), true);
  assert.deepEqual(
    await page.evaluate(() => ({
      board: getComputedStyle(document.getElementById('arena-overlay'), '::before').animationName,
      blur: getComputedStyle(document.getElementById('arena-overlay')).backdropFilter,
      standings: getComputedStyle(document.getElementById('rank-panel')).animationName,
      counter: getComputedStyle(document.getElementById('start-countdown')).opacity,
    })),
    {
      board: 'countdown-fade-out',
      blur: 'blur(2px)',
      standings: 'countdown-fade-in',
      counter: '1',
    },
  );
  assert.equal(await page.locator('#match-logs').boundingBox(), null);
  const scoreCards = page.locator('#scoreboard .score-card');
  assert.deepEqual(
    await scoreCards.locator('.name span').allTextContents(),
    players.map((player) => player.name),
  );
  assert.deepEqual(
    await scoreCards.locator('.score').allTextContents(),
    players.map(() => '0'),
  );
  const matchLayout = () =>
    page.evaluate(() =>
      ['#arena-heading', '.canvas-wrap', '#rank-panel'].map((selector) => {
        const { x, y, width, height } = document.querySelector(selector).getBoundingClientRect();
        return { x: x + scrollX, y: y + scrollY, width, height };
      }),
    );
  const countdownLayout = await matchLayout();
  const waiting = await request(app.execution.port, `/internal/v1/matches/${id}`, {
    headers: { authorization: `Bearer ${app.key}` },
  });
  assert.equal(waiting.body.state, 'prepared', 'Reconciliation must leave the engine waiting');
  assert.equal(waiting.body.snapshot, null, 'No game turn may run during countdown');
  await page
    .locator('#countdown-number')
    .filter({ hasText: /^시작!$/ })
    .waitFor();
  assert.deepEqual(
    await page.evaluate(() => ({
      cover: getComputedStyle(document.getElementById('arena-overlay'), '::before').opacity,
      blur: getComputedStyle(document.getElementById('arena-overlay')).backdropFilter,
      standings: getComputedStyle(document.getElementById('rank-panel')).opacity,
    })),
    { cover: '0', blur: 'blur(2px)', standings: '1' },
  );
  try {
    await startRequested;
    assert.equal(await page.locator('#setup-progress').isHidden(), true);
    assert.equal(await page.locator('#start-countdown').isHidden(), true);
  } finally {
    releaseStart();
  }
  const startResponse = await started;
  assert.equal(startResponse.status(), 200, await startResponse.text());
  await page.locator('#stop-button').waitFor({ state: 'visible' });
  await page.locator('#scoreboard').waitFor({ state: 'visible' });
  assert.equal(await page.locator('#setup-progress').isHidden(), true);
  assert.equal(await page.locator('#arena-overlay').isHidden(), true);
  assert.equal(
    await page
      .locator('#arena-overlay')
      .evaluate((overlay) => getComputedStyle(overlay).backdropFilter),
    'none',
  );
  assert.deepEqual(await matchLayout(), countdownLayout, 'Starting preserves the countdown layout');
  assert.equal(await page.locator('#match-logs').isVisible(), true);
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
  assert.equal(await page.locator('#rank-heading').innerText(), '최종 순위');
  await mkdir('artifacts', { recursive: true });
  await page.screenshot({ path: 'artifacts/backend-browser-results.png', fullPage: true });
  await page.setViewportSize({ width: 1440, height: 980 });
  await page.goto(base + '/');
  await page.locator('#recent-codes').getByText('split backend browser').waitFor();
  const mapHistory = `#history/map/${encodeURIComponent(custom.id)}`;
  const mapMenu = page.locator('#sidebar-history');
  await mapMenu.locator(`a[href="${mapHistory}"]`).waitFor();
  assert.equal(await mapMenu.locator(`a[href="#history/${id}"]`).count(), 0);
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
  await page.locator('#workspace-body .list-tools [data-new-algorithm]').click();
  await page.locator('#new-dialog').waitFor({ state: 'visible' });
  await page.click('#cancel-new');
  assert.equal(page.url(), base + '/#codes');
  await toggle.click();
  const filters = page.locator('#sidebar-codes');
  assert.deepEqual(await filters.getByRole('link').allTextContents(), ['js', 'C#', '전체']);
  const workspace = page.locator('#workspace-body');
  await filters.getByRole('link', { name: 'js' }).click();
  await page.waitForURL('**/#codes/javascript');
  await workspace.getByText('split backend browser', { exact: true }).waitFor();
  await filters.getByRole('link', { name: 'C#' }).click();
  await workspace.getByText('저장된 C# 코드가 없습니다.').waitFor();

  const csharpName = 'C# 필터 확인용 코드';
  const codeList = /\/api\/algorithms\?limit=/;
  const addCSharpRow = async (route) => {
    const response = await route.fetch();
    const data = await response.json();
    data.algorithms.push({
      id: '11111111-1111-4111-8111-111111111111',
      name: csharpName,
      language: 'csharp',
      revision: 10,
    });
    await route.fulfill({ response, json: data });
  };
  await page.route(codeList, addCSharpRow);
  try {
    await page.reload();
    await workspace.getByText(csharpName, { exact: true }).waitFor();
    assert.equal(await filters.locator('[aria-current="page"]').textContent(), 'C#');
    assert.equal(await workspace.getByText('split backend browser', { exact: true }).count(), 0);
    await filters.getByRole('link', { name: 'js' }).click();
    await workspace.getByText('split backend browser', { exact: true }).waitFor();
    assert.equal(await workspace.getByText(csharpName, { exact: true }).count(), 0);
    await filters.getByRole('link', { name: '전체' }).click();
    await workspace.getByText(csharpName, { exact: true }).waitFor();
    assert.equal(await workspace.getByText('split backend browser', { exact: true }).count(), 1);
    const revisions = async () =>
      (await workspace.locator('tbody td:nth-child(3)').allTextContents()).map((value) =>
        Number(value.slice(1)),
      );
    const revisionSort = workspace.getByRole('button', { name: '버전', exact: true });
    await revisionSort.click();
    const ascending = await revisions();
    assert.deepEqual(
      ascending,
      [...ascending].sort((a, b) => a - b),
    );
    assert.equal(ascending.at(-1), 10);
    await revisionSort.press('Enter');
    assert.deepEqual(await revisions(), [...ascending].reverse());
    assert.equal(await workspace.locator('th[aria-sort="descending"]').textContent(), '버전↓');
    assert.equal(await revisionSort.evaluate((button) => document.activeElement === button), true);
    await page.locator('.brand').click();
    await page.getByRole('link', { name: '내 알고리즘 전체 보기' }).click();
    await workspace.getByText(csharpName, { exact: true }).waitFor();
    assert.equal(new URL(page.url()).hash, '#codes');
  } finally {
    await page.unroute(codeList, addCSharpRow);
  }
  await workspace.getByRole('link', { name: 'split backend browser' }).click();
  await page.locator('#document-title').filter({ hasText: 'split backend browser' }).waitFor();
  assert.equal(await page.locator('#algorithm-language').textContent(), 'JavaScript');
  assert.ok(
    await page
      .locator('#new')
      .evaluate(
        (button) =>
          button.getBoundingClientRect().bottom <
          document.querySelector('#load-mode').getBoundingClientRect().top,
      ),
    'Create is one row above the load action',
  );
  assert.match(await page.locator('#new').textContent(), /새로 만들기/);
  await page.click('#document-title');
  await page.fill('#rename-name', '저장하지 않은 이름');
  await page.click('#new');
  assert.equal(await page.locator('#document-name-changed').isVisible(), true);
  assert.match(await page.locator('#save-state').textContent(), /미저장 변경/);
  await page.fill('#new-name', '새 이름');
  page.once('dialog', (dialog) => {
    assert.match(dialog.message(), /미저장 변경/);
    return dialog.dismiss();
  });
  await page.click('#confirm-new');
  assert.equal(await page.locator('#new-dialog').isVisible(), true);
  await page.click('#cancel-new');
  await page.click('#document-title');
  await page.fill('#rename-name', 'split backend browser');
  await page.locator('#rename-name').press('Tab');
  assert.equal(await page.locator('#document-name-changed').isVisible(), false);
  assert.equal(await page.locator('#save-state').textContent(), '저장됨');
  await page.locator('.cm-content').fill('// unsaved navigation check');
  assert.equal(await page.locator('#document-name-changed').isVisible(), false);
  page.once('dialog', (dialog) => dialog.dismiss());
  await page.click('#workbench-back');
  assert.equal(await page.locator('#code').inputValue(), '// unsaved navigation check');
  page.once('dialog', (dialog) => dialog.accept('버리기'));
  await page.click('#workbench-back');
  await page.waitForURL(base + '/#codes');
  const directEditor = await context.newPage();
  await directEditor.goto(base + '/editor');
  await directEditor.locator('#workbench').waitFor();
  await directEditor.locator('.cm-content').fill('// unsaved draft without an id');
  assert.equal(
    await directEditor.evaluate(() => {
      const event = new Event('beforeunload', { cancelable: true });
      window.dispatchEvent(event);
      return event.defaultPrevented;
    }),
    true,
  );
  directEditor.once('dialog', (dialog) => dialog.accept('버리기'));
  await directEditor.click('#workbench-back');
  await directEditor.waitForURL(base + '/');
  await directEditor.close();

  const createdForDeletion = await page.request.post(base + '/api/algorithms', {
    data: { name: '삭제 확인용 코드', source: example },
  });
  assert.equal(createdForDeletion.status(), 201, await createdForDeletion.text());
  const deletionTarget = await createdForDeletion.json();
  const deletionPath = `/api/algorithms/${deletionTarget.id}`;
  const deletionLink = `/editor?algorithmId=${deletionTarget.id}`;
  const deleteButton = page.locator(`[data-delete-code="${deletionTarget.id}"]`);
  const deleteModal = page.getByRole('dialog', { name: '알고리즘 삭제' });
  await page.reload();
  await deleteButton.click();
  assert.equal(await deleteModal.locator('#delete-code-name').textContent(), '삭제 확인용 코드');
  await page.keyboard.press('Escape');
  await deleteModal.waitFor({ state: 'hidden' });
  assert.equal((await page.request.get(base + deletionPath)).status(), 200);

  await deleteButton.click();
  const revisedName = '다른 탭에서 수정한 코드';
  const revisedToDelete = await page.request.put(base + deletionPath, {
    data: { name: revisedName, source: example, revision: deletionTarget.revision },
  });
  assert.equal(revisedToDelete.status(), 200, await revisedToDelete.text());
  await deleteModal.getByRole('button', { name: '삭제', exact: true }).click();
  await deleteModal
    .getByRole('alert')
    .filter({ hasText: /최신 버전/ })
    .waitFor();
  assert.equal(await deleteModal.locator('#confirm-code-delete').isDisabled(), true);
  await deleteModal.getByRole('button', { name: '취소' }).click();
  await page.locator('#workspace-body').getByText(revisedName, { exact: true }).waitFor();

  await page.setViewportSize({ width: 390, height: 844 });
  await deleteButton.click();
  assert.equal(await deleteModal.locator('#delete-code-name').textContent(), revisedName);
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  await deleteModal.getByRole('button', { name: '삭제', exact: true }).click();
  await page
    .locator('#code-delete-status')
    .filter({ hasText: /코드를 삭제했습니다/ })
    .waitFor();
  await deleteButton.waitFor({ state: 'detached' });
  assert.equal(await page.locator('#sidebar-codes li').count(), 3);
  assert.equal(await page.locator(`#recent-codes a[href="${deletionLink}"]`).count(), 0);
  assert.equal((await page.request.get(base + deletionPath)).status(), 404);
  const deletedEditor = await context.newPage();
  await deletedEditor.goto(base + deletionLink);
  await deletedEditor
    .locator('#notice')
    .filter({ hasText: '저장된 코드를 불러오지 못했습니다' })
    .waitFor();
  assert.notEqual(await deletedEditor.locator('#code').inputValue(), example);
  await deletedEditor.close();
  await page.setViewportSize({ width: 1440, height: 980 });

  const historyList = /\/api\/history\?limit=/;
  const earlier = {
    id: '22222222-2222-4222-8222-222222222222',
    mapId: custom.id,
    mapName: '이름 변경 전 맵',
    playedAt: '2000-01-01T00:00:00.000Z',
    score: 10000,
  };
  const second = {
    ...earlier,
    id: '33333333-3333-4333-8333-333333333333',
    playedAt: '2001-01-01T00:00:00.000Z',
    score: 2,
  };
  const otherMap = {
    ...earlier,
    id: '44444444-4444-4444-8444-444444444444',
    mapId: 'other-test-map',
    mapName: '다른 테스트 맵',
  };
  const addHistoryRows = async (route) => {
    const response = await route.fetch();
    const data = await response.json();
    if (data.history.some((item) => item.id === id)) data.history.push(second, earlier, otherMap);
    await route.fulfill({ response, json: data });
  };
  await page.route(historyList, addHistoryRows);
  try {
    await page.goto(base + '/#history');
    await page.reload();
    await page
      .locator('#workspace-title')
      .filter({ hasText: /^게임 기록$/ })
      .waitFor();
    await workspace.getByText(otherMap.mapName, { exact: true }).waitFor();
    assert.equal(await mapMenu.getByText(earlier.mapName).count(), 0);
    const mapLink = mapMenu.locator(`a[href="${mapHistory}"]`);
    assert.equal(await mapLink.count(), 1);
    await mapLink.click();
    await page
      .locator('#workspace-title')
      .filter({ hasText: `게임 기록 · ${custom.name}` })
      .waitFor();
    assert.equal(await mapLink.getAttribute('aria-current'), 'page');
    assert.equal(await workspace.getByText(otherMap.mapName, { exact: true }).count(), 0);
    assert.equal(await workspace.locator('tbody tr').count(), 3);
    const scores = async () =>
      (await workspace.locator('tbody .score').allTextContents()).map((value) =>
        Number(value.replace(/[^0-9]/g, '')),
      );
    const scoreSort = workspace.getByRole('button', { name: '점수', exact: true });
    await scoreSort.click();
    const ascending = await scores();
    assert.deepEqual(
      ascending,
      [...ascending].sort((a, b) => a - b),
    );
    assert.equal(ascending.at(-1), 10000);
    await scoreSort.click();
    assert.deepEqual(await scores(), [...ascending].reverse());
    await workspace.getByRole('button', { name: '일시', exact: true }).click();
    assert.equal(
      await workspace.locator('tbody tr').first().locator('a').first().getAttribute('href'),
      `${mapHistory}/${earlier.id}`,
    );
    const actualMatch = workspace.locator(`a[href="${mapHistory}/${id}"]`).last();
    await actualMatch.click();
    await page.locator('#workspace-title').filter({ hasText: '경기 결과' }).waitFor();
    await page.getByRole('link', { name: '← 게임 기록' }).click();
    assert.equal(new URL(page.url()).hash, mapHistory);
    assert.equal(await workspace.locator('th[aria-sort="ascending"]').textContent(), '일시↑');
    await actualMatch.click();
  } finally {
    await page.unroute(historyList, addHistoryRows);
  }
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

  const listsPage = await context.newPage();
  await listsPage.setViewportSize({ width: 390, height: 844 });
  const fixtures = Array.from({ length: 13 }, (_, index) => ({
    id: `55555555-5555-4555-8555-${String(index + 1).padStart(12, '0')}`,
    name: `코드 ${index + 1}`,
    language: index < 11 ? 'javascript' : 'csharp',
    revision: index + 1,
    updatedAt: new Date(Date.UTC(2025, 0, index + 1)).toISOString(),
  }));
  let savedCodes = fixtures;
  await listsPage.route(codeList, (route) => route.fulfill({ json: { algorithms: savedCodes } }));
  await listsPage.route(historyList, (route) =>
    route.fulfill({
      json: {
        history: fixtures
          .slice()
          .reverse()
          .map((item) => ({
            id: item.id,
            mapId: item.revision <= 11 ? 'first-map' : 'second-map',
            mapName: item.revision <= 11 ? '첫째 맵' : '둘째 맵',
            score: item.revision,
            playedAt: item.updatedAt,
          })),
      },
    }),
  );
  await listsPage.goto(base + '/#codes');
  const rows = listsPage.locator('#workspace-body tbody tr');
  const pageStatus = listsPage.locator('.list-page-status');
  const nextPage = listsPage.getByRole('button', { name: '다음 페이지' });
  const previousPage = listsPage.getByRole('button', { name: '이전 페이지' });
  await pageStatus.filter({ hasText: '1 / 2 페이지' }).waitFor();
  assert.equal(await rows.count(), 10);
  assert.equal(await previousPage.isDisabled(), true);
  await nextPage.click();
  assert.equal(await rows.count(), 3);
  assert.equal(await nextPage.isDisabled(), true);
  await listsPage.getByRole('button', { name: '버전', exact: true }).click();
  assert.equal(await pageStatus.textContent(), '1 / 2 페이지');
  assert.equal(await rows.first().locator('td').nth(2).textContent(), 'v1');
  await nextPage.click();
  assert.equal(await rows.first().locator('td').nth(2).textContent(), 'v11');
  await listsPage.locator('[aria-controls="sidebar-codes"]').click();
  await listsPage.locator('#sidebar-codes a[data-language="javascript"]').click();
  await pageStatus.filter({ hasText: '1 / 2 페이지' }).waitFor();
  assert.equal(await rows.count(), 10);
  await nextPage.click();
  assert.equal(await rows.count(), 1);
  const lastJavaScript = fixtures[10];
  await listsPage.route(`**/api/algorithms/${lastJavaScript.id}?revision=*`, (route) => {
    assert.equal(route.request().method(), 'DELETE');
    savedCodes = savedCodes.filter((item) => item.id !== lastJavaScript.id);
    return route.fulfill({ json: { ok: true } });
  });
  await rows.first().locator('[data-delete-code]').click();
  await listsPage.locator('#confirm-code-delete').click();
  await listsPage
    .locator('#code-delete-status')
    .filter({ hasText: /삭제했습니다/ })
    .waitFor();
  assert.equal(await rows.count(), 10);
  assert.equal(await pageStatus.isHidden(), true);
  await listsPage.locator('#sidebar-codes a[data-language="csharp"]').click();
  await rows.getByText('코드 12', { exact: true }).waitFor();
  assert.equal(await rows.count(), 2);
  assert.equal(await pageStatus.isHidden(), true);

  await listsPage.locator('#nav-history').click();
  await pageStatus.filter({ hasText: '1 / 2 페이지' }).waitFor();
  assert.equal(await rows.count(), 10);
  await listsPage.locator('[aria-controls="sidebar-history"]').click();
  await listsPage.locator('#sidebar-history a[href="#history/map/first-map"]').click();
  await listsPage
    .locator('#workspace-title')
    .filter({ hasText: /첫째 맵/ })
    .waitFor();
  await nextPage.click();
  assert.equal(await rows.count(), 1);
  assert.equal(await rows.first().locator('.score').textContent(), '1점');
  await rows.first().getByRole('link', { name: '결과·로그 보기' }).click();
  await listsPage.getByRole('link', { name: '← 게임 기록' }).click();
  await pageStatus.filter({ hasText: '2 / 2 페이지' }).waitFor();
  await previousPage.click();
  assert.equal(await rows.count(), 10);
  assert.ok(await listsPage.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  await listsPage.close();

  {
    const privateMarker = 'PRIVATE_OPPONENT_DEBUG';
    const opponentLanguage = mixedDuel ? 'csharp' : 'javascript';
    if (mixedDuel) {
      const { languages } = await (await page.request.get(base + '/api/languages')).json();
      assert.ok(
        languages.some((item) => item.id === 'csharp' && item.enabled),
        'Enable C# for the mixed duel test.',
      );
    }
    const publisherCode = mixedDuel
      ? `public class Player {
      public void Initialize(int myNumber, int column, int row) {}
      public string GetName() { return "${privateMarker}"; }
      public int MoveNext(int[] map, int myPosition, int[] items) {
        Debug.Print("${privateMarker}");
        return 0;
      }
    }`
      : `module.exports = class Player {
    initialize() {}
    getName() { return '${privateMarker}'; }
    moveNext() { debug.print('${privateMarker}'); return 0; }
  };`;
    const registered = await page.request.post(base + '/api/algorithms', {
      data: { name: '브라우저 대결 상대', language: opponentLanguage, source: publisherCode },
    });
    assert.equal(registered.status(), 201, await registered.text());
    const publishedAlgorithm = await registered.json();
    await page.goto(base + '/#codes');
    await page.reload();
    const publicationRow = page.locator('tbody tr').filter({ hasText: '브라우저 대결 상대' });
    await publicationRow.getByRole('button', { name: '대결 상대로 등록' }).click();
    await page.locator('#publication-save').click();
    await publicationRow.getByRole('button', { name: '등록 관리 · v1' }).waitFor();
    const ownOpponents = await page.request.get(base + '/api/algorithm-opponents');
    assert.equal((await ownOpponents.json()).opponents.length, 0);
    const revised = await page.request.put(base + `/api/algorithms/${publishedAlgorithm.id}`, {
      data: {
        name: '아직 등록하지 않은 버전',
        revision: publishedAlgorithm.revision,
        source: publisherCode + '\n// new revision',
      },
    });
    assert.equal(revised.status(), 200, await revised.text());

    const challenger = await browser.newContext({ viewport: { width: 1440, height: 1000 } });
    const gamePage = await challenger.newPage();
    await gamePage.goto(base + '/signin');
    await gamePage.locator('#authenticate:enabled').waitFor();
    await gamePage.selectOption('#identity', 'tester@company.test');
    await gamePage.click('#authenticate');
    await gamePage.waitForURL(base + '/');
    assert.equal(
      (
        await gamePage.request.get(base + `/api/algorithms/${publishedAlgorithm.id}/source`)
      ).status(),
      404,
    );
    const { opponents } = await (
      await gamePage.request.get(base + '/api/algorithm-opponents')
    ).json();
    const opponent = opponents.find((item) => item.name === '브라우저 대결 상대');
    assert.equal(opponent.revision, 1);
    assert.equal(opponent.language, opponentLanguage);
    assert.deepEqual(Object.keys(opponent).sort(), [
      'id',
      'language',
      'name',
      'nickname',
      'revision',
    ]);
    await gamePage.goto(base + '/game');
    await gamePage
      .locator('#match-mode option[value="public-duel"]:enabled')
      .waitFor({ state: 'attached' });
    await gamePage.selectOption('#match-mode', 'public-duel');
    await gamePage.selectOption('#registered-select', opponent.id);
    await gamePage.locator('#algorithm-file').setInputFiles({
      name: 'challenger.js',
      mimeType: 'text/javascript',
      buffer: Buffer.from(example),
    });
    await gamePage.click('#file-next');
    await gamePage.selectOption('#map-select', custom.id);
    assert.equal(await gamePage.locator('#dummy-count').inputValue(), '0');
    await gamePage.selectOption('#dummy-count', '2');
    await gamePage
      .locator('#participant-summary')
      .filter({ hasText: '나 + 상대 + 봇 2명 · 총 4명' })
      .waitFor();
    await gamePage.click('#settings-next');
    await gamePage.click('#position-next');
    await gamePage
      .locator('#position-summary')
      .filter({ hasText: /봇 1.*봇 2/ })
      .waitFor();
    const preparedDuel = gamePage.waitForResponse(
      (response) => response.url().endsWith('/api/matches/prepare') && response.status() === 201,
    );
    await gamePage.click('#start-button');
    const preparedResponse = await preparedDuel;
    const { id: publicMatchId, players } = await preparedResponse.json();
    const publicationPath = base + `/api/algorithms/${publishedAlgorithm.id}/publication`;
    const oldPublicationPath = publicationPath + `?expectedPublicationId=${opponent.id}`;
    assert.deepEqual(
      players.map((player) => player.role),
      ['current', 'opponent', 'bot', 'bot'],
    );
    assert.equal(players[1].name, opponent.name);
    await gamePage.locator('#start-countdown').waitFor({ state: 'visible' });
    assert.equal(await gamePage.locator('#match-loading').isHidden(), true);
    const started = gamePage.waitForResponse(
      (response) =>
        response.url().endsWith(`/api/matches/${publicMatchId}/start`) && response.status() === 200,
    );
    assert.equal((await page.request.delete(oldPublicationPath)).status(), 200);
    await started;
    await gamePage.locator('#result-podium').waitFor({ timeout: 120000 });
    assert.match(
      await gamePage.locator('#arena-message p').textContent(),
      /대결 (승리|무승부|패배)/,
    );
    const matchPath = base + '/api/matches/' + publicMatchId;
    const snapshot = await (await gamePage.request.get(matchPath)).json();
    assert.ok(snapshot.game.players[1].stats.algorithmCalls > 0);
    for (const path of ['', '/events', '/recording']) {
      const response = await gamePage.request.get(matchPath + path);
      assert.equal(response.status(), 200);
      assert.doesNotMatch(await response.text(), new RegExp(privateMarker + '|sourceKey'));
    }
    const { history: challengerHistory } = await (
      await gamePage.request.get(base + '/api/history')
    ).json();
    const result = challengerHistory.find((entry) => entry.matchId === publicMatchId);
    assert.equal(result.opponentName, opponent.name);
    assert.equal(result.botCount, 2);
    await assertMatchSourcesRemoved(publicMatchId);
    const expired = await gamePage.request.post(base + '/api/matches/prepare', {
      data: {
        mode: 'public-duel',
        mapId: custom.id,
        startSlot: 0,
        dummyCount: 0,
        blackMatter: false,
        destroyWalls: false,
        source: example,
        opponentRegistrationId: opponent.id,
        opponentRegistrationVersion: opponent.revision,
      },
    });
    assert.equal((await expired.json()).code, 'opponent_unavailable');

    const staleReplace = await page.request.put(oldPublicationPath, { data: { revision: 2 } });
    assert.equal(staleReplace.status(), 409);
    assert.equal((await staleReplace.json()).code, 'publication_changed');
    const replacement = await page.request.put(publicationPath + '?expectedPublicationId=', {
      data: { revision: 2 },
    });
    assert.equal(replacement.status(), 200);
    const { publication } = await replacement.json();
    const staleRemoval = await page.request.delete(oldPublicationPath);
    assert.equal(staleRemoval.status(), 409);
    assert.equal((await staleRemoval.json()).code, 'publication_changed');
    const current = await (await gamePage.request.get(base + '/api/algorithm-opponents')).json();
    assert.deepEqual(
      current.opponents.map((item) => item.id),
      [publication.id],
    );

    // Replay the same standings with an infrastructure failure to check the result message.
    snapshot.game.reason = 'recording-failure';
    await gamePage.route(matchPath + '/events', (route) =>
      route.fulfill({
        contentType: 'text/event-stream',
        body: `event: snapshot\ndata: ${JSON.stringify(snapshot)}\n\n`,
      }),
    );
    await gamePage.evaluate((id) => sessionStorage.setItem('coinhunter-match', id), publicMatchId);
    await gamePage.reload();
    await gamePage.locator('#result-podium').waitFor({ state: 'visible' });
    assert.match(await gamePage.locator('#arena-message p').textContent(), /경기 기록 저장에 실패/);
    assert.doesNotMatch(
      await gamePage.locator('#arena-message p').textContent(),
      /승리|무승부|패배/,
    );
    await challenger.close();
  }

  assert.deepEqual(errors, []);
  assert.deepEqual(failedRequests, []);
  console.log(
    `PASS split browser (${usePostgres ? 'PostgreSQL' : 'file'}): profile, home, editor, maps, game, history, and registered opponent duel with bots and private diagnostics.`,
  );
} finally {
  await browser?.close();
  await app.close();
}
