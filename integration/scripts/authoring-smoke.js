import assert from 'node:assert/strict';
import { mkdtemp, rm, mkdir, readFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { chromium } from 'playwright-core';
import { FileAccountRepository } from '../../backend/node/src/persistence/file-account-repository.js';
import { createAuthoring } from '../../backend/node/src/authoring-api.js';
import { createGameServer } from './legacy-server.js';

const dir = await mkdtemp(join(tmpdir(), 'coinhunter-editor-'));
const accounts = new FileAccountRepository(join(dir, 'store.json'));
await accounts.bootstrapAdmin('admin@company.test');
const { server, close } = createGameServer({
  authoring: createAuthoring({
    accounts,
  }),
});
await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
const base = `http://127.0.0.1:${server.address().port}`;
const browser = await chromium.launch({
  executablePath:
    process.env.COINHUNTER_BROWSER ||
    'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
  headless: true,
});
try {
  const page = await browser.newPage({ viewport: { width: 1550, height: 1100 } });
  const errors = [];
  const aiRequests = [];
  page.on('request', (request) => {
    if (new URL(request.url()).pathname.startsWith('/api/ai/')) aiRequests.push(request.url());
  });
  page.on('pageerror', (error) => errors.push(error.message));
  const warnsOnExit = () =>
    page.evaluate(() => {
      const event = new Event('beforeunload', { cancelable: true });
      window.dispatchEvent(event);
      return event.defaultPrevented;
    });
  const expectNoDialog = async (action) => {
    const dialogs = [];
    const onDialog = (dialog) => {
      dialogs.push(dialog.message());
      void dialog.dismiss();
    };
    page.on('dialog', onDialog);
    try {
      await action();
    } finally {
      page.off('dialog', onDialog);
    }
    assert.deepEqual(dialogs, []);
  };
  await page.goto(base + '/');
  await page.waitForURL(base + '/signin');
  assert.equal(
    await page.locator('link[rel="icon"]').getAttribute('href'),
    '/coin-hunter-icon.svg',
  );
  const iconResponse = await page.request.get(base + '/coin-hunter-icon.svg');
  assert.equal(iconResponse.status(), 200);
  assert.match(iconResponse.headers()['content-type'], /^image\/svg\+xml/);
  await page.locator('#guest-link').waitFor({ state: 'visible' });
  await page.locator('#guest-help').waitFor({ state: 'visible' });
  assert.match(await page.locator('#guest-help').textContent(), /알고리즘 파일/);
  assert.equal(await page.getByText('다시 만나서 반갑습니다').count(), 0);
  assert.match(await page.locator('#destination').textContent(), /홈 화면/);
  assert.equal(await page.locator('.choices').count(), 0);
  const videoResponse = await page.request.get(base + '/assets/login-gameplay.mp4');
  assert.equal(videoResponse.status(), 200);
  assert.match(videoResponse.headers()['content-type'], /^video\/mp4/);
  assert.ok((await videoResponse.body()).length <= 1_000_000, 'Login video stays within 1 MB');
  await page.locator('.landing-video').evaluate(async (video) => {
    if (video.readyState < 2)
      await new Promise((resolve, reject) => {
        video.addEventListener('loadeddata', resolve, { once: true });
        video.addEventListener('error', reject, { once: true });
      });
  });
  assert.equal(await page.locator('.landing-video').evaluate((video) => video.videoWidth), 960);
  assert.ok(
    (await page.locator('.landing-video').evaluate((video) => video.duration)) >= 19,
    'The landing video includes both map recordings',
  );
  await mkdir('artifacts', { recursive: true });
  await page.screenshot({ path: 'artifacts/signin-desktop.png', fullPage: true });
  const mobile = await browser.newPage({ viewport: { width: 390, height: 844 } });
  await mobile.goto(base + '/signin');
  await mobile.locator('#authenticate:enabled').waitFor();
  assert.equal(
    await mobile.evaluate(() => document.documentElement.scrollWidth <= innerWidth),
    true,
    'Login page fits a mobile viewport',
  );
  await mobile.screenshot({ path: 'artifacts/signin-mobile.png', fullPage: true });
  await mobile.close();
  await page.goto(base + '/signin?next=%2Feditor');
  await page.locator('#guest-link').waitFor({ state: 'visible' });
  await page.goto(base + '/signin');
  await page.locator('#guest-link').waitFor({ state: 'visible' });
  await page.click('#guest-link');
  await page.waitForURL(base + '/game');
  await page.goto(base + '/');
  await page.waitForURL(base + '/signin');
  await page.click('#signup-tab');
  await page.waitForURL(base + '/signup?next=%2F');
  await page.locator('#authenticate:enabled').waitFor();
  await page.screenshot({ path: 'artifacts/signup-desktop.png', fullPage: true });
  await page.click('#authenticate');
  await page.waitForURL(base + '/');
  await page.locator('button#go-editor').waitFor();
  await page.locator('#profile-menu summary').click();
  await page.locator('#go-admin').waitFor({ state: 'visible' });
  await page.click('#go-admin');
  await page.waitForURL(base + '/admin');
  assert.equal(await page.locator('.admin-panel').count(), 2);
  await page.locator('#user-management').waitFor({ state: 'visible' });
  const ownRow = page.locator('.admin-user-row').filter({ hasText: 'admin@company.test' });
  assert.equal(await ownRow.locator('select').isDisabled(), true);
  assert.equal(
    await ownRow.getByRole('button', { name: '이용 중지', exact: true }).isDisabled(),
    true,
  );
  await page.screenshot({ path: 'artifacts/admin-desktop.png', fullPage: true });
  await page.setViewportSize({ width: 390, height: 844 });
  assert.equal(
    await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth),
    true,
    'Admin page fits a mobile viewport',
  );
  await page.screenshot({ path: 'artifacts/admin-mobile.png', fullPage: true });
  await page.setViewportSize({ width: 1550, height: 1100 });
  await page.click('.back-link');
  await page.waitForURL(base + '/');
  await page.setViewportSize({ width: 390, height: 844 });
  assert.equal(
    await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth),
    true,
    'Admin entry fits the home page on mobile',
  );
  await page.screenshot({ path: 'artifacts/entry-admin-mobile.png', fullPage: true });
  await page.setViewportSize({ width: 1550, height: 1100 });
  const regular = await browser.newPage();
  await regular.goto(base + '/signin');
  await regular.locator('#authenticate:enabled').waitFor();
  await regular.selectOption('#identity', 'developer@company.test');
  await regular.click('#authenticate');
  await regular.waitForURL(base + '/');
  assert.equal(await regular.locator('#go-admin').isVisible(), false);
  await regular.locator('#profile-menu summary').click();
  assert.equal(await regular.locator('#go-admin').isVisible(), false);
  assert.equal((await regular.goto(base + '/admin')).status(), 403);
  await regular.close();
  await page.goto(base + '/admin');
  await page.locator('#user-management').waitFor({ state: 'visible' });
  await page.locator('#user-search').fill('developer@company.test');
  assert.equal(await page.locator('.admin-user-row').count(), 1);
  const developerRow = page.locator('.admin-user-row');
  await developerRow.locator('select').selectOption('admin');
  page.once('dialog', (dialog) => dialog.accept());
  await developerRow.getByRole('button', { name: '이용 중지', exact: true }).click();
  await developerRow
    .locator('.user-state')
    .filter({ hasText: '이용 중지 · 일반 사용자' })
    .waitFor();
  await page.locator('#active-filter').selectOption('active');
  assert.equal(await page.locator('.admin-user-row').count(), 0);
  await page.locator('#active-filter').selectOption('all');
  page.once('dialog', (dialog) => dialog.accept());
  await developerRow.getByRole('button', { name: '이용 허용', exact: true }).click();
  await developerRow
    .locator('.user-state')
    .filter({ hasText: '이용 가능 · 일반 사용자' })
    .waitFor();
  await developerRow.locator('select').selectOption('admin');
  page.once('dialog', (dialog) => dialog.accept());
  await developerRow.getByRole('button', { name: '권한 저장', exact: true }).click();
  await developerRow.locator('.user-state').filter({ hasText: '이용 가능 · 관리자' }).waitFor();
  await developerRow.locator('select').selectOption('user');
  page.once('dialog', (dialog) => dialog.accept());
  await developerRow.getByRole('button', { name: '권한 저장', exact: true }).click();
  await developerRow
    .locator('.user-state')
    .filter({ hasText: '이용 가능 · 일반 사용자' })
    .waitFor();
  await page.locator('#user-search').fill('');
  await page.locator('#role-filter').selectOption('admin');
  assert.equal(await page.locator('.admin-user-row').count(), 1);
  await page.locator('#role-filter').selectOption('all');
  await page.screenshot({ path: 'artifacts/admin-users-desktop.png', fullPage: true });
  await page.goto(base + '/game');
  await page.locator('#account-bar .admin-link[href="/admin"]').waitFor({ state: 'visible' });
  await page.goto(base + '/');
  await page.locator('#go-editor').waitFor({ state: 'visible' });
  assert.equal(
    await page.locator('header .brand img').getAttribute('src'),
    '/coin-hunter-icon.svg',
  );
  assert.equal(
    await page.locator('header .brand img').evaluate((image) => image.naturalWidth > 0),
    true,
  );
  assert.equal(await page.locator('#nav-codes img').getAttribute('src'), '/algorithm-braces.svg');
  assert.equal(
    await page.locator('#nav-codes img').evaluate((image) => image.naturalWidth > 0),
    true,
  );
  for (const choice of ['#nav-codes', '#go-game'])
    assert.equal(
      await page.locator(`${choice} .icon`).evaluate((icon) => {
        const symbol = icon.getBoundingClientRect();
        const title = icon.parentElement.getBoundingClientRect();
        return Math.abs((symbol.top + symbol.bottom - title.top - title.bottom) / 2) < 1;
      }),
      true,
      `${choice} icon and title share a row`,
    );
  await page.screenshot({ path: 'artifacts/entry-desktop.png', fullPage: true });
  await page.click('#go-editor');
  await page.fill('#new-name', '새 알고리즘');
  await page.click('#confirm-new');
  await page.waitForSelector('#workbench', { state: 'visible' });
  assert.deepEqual(aiRequests, [], 'Offline workbench entry does not initialize API connections');
  assert.equal(await page.locator('#assistant-prompt-panel').isVisible(), true);
  for (const selector of [
    '#assistant-api-tab',
    '#assistant-prompt-tab',
    '#ai-dialog',
    '#ai-model',
    '#ai-connection',
  ])
    assert.equal(await page.locator(selector).count(), 0, `${selector} is removed, not hidden`);
  assert.equal(await page.locator('#admin').count(), 0);
  await page.locator('#account-bar .admin-link[href="/admin"]').waitFor({ state: 'visible' });
  assert.equal(await warnsOnExit(), false, 'The new document does not warn on exit');
  assert.equal(
    await page.locator('#document-origin').textContent(),
    '내 저장 코드에서 불러옴 · 새 알고리즘',
  );
  const initialBlank = await page.locator('#code').inputValue();
  assert.match(initialBlank, /initialize\(myNumber, column, row\) \{\s*\}/);
  assert.match(initialBlank, /getName\(\) \{\s*return '새 알고리즘';/);
  assert.match(initialBlank, /moveNext\(map, myPosition, items\) \{\s*return -1;/);
  assert.equal(await page.locator('#save-state').textContent(), '저장됨');
  for (const [href, label] of [
    ['/', '시작 화면'],
    ['/game', '게임 플레이'],
  ]) {
    const link = page.locator(`.header-nav a[href="${href}"]`);
    assert.equal(await link.getAttribute('aria-label'), label);
    assert.equal(await link.getAttribute('data-tooltip'), label);
    assert.equal(await link.locator('svg use').count(), 1);
    assert.equal((await link.textContent()).trim(), '');
  }
  assert.equal(
    await page.locator('header h1').evaluate((title) => {
      const box = title.getBoundingClientRect();
      return Math.abs((box.left + box.right) / 2 - innerWidth / 2) < 1;
    }),
    true,
    'Workbench title is centered in its own header row',
  );
  assert.equal(await page.locator('header h1 img').getAttribute('src'), '/algorithm-braces.svg');
  assert.equal(
    await page.locator('header h1 img').evaluate((image) => image.naturalWidth > 0),
    true,
  );
  for (const id of [
    'new',
    'load-mode',
    'undo',
    'redo',
    'validate',
    'find',
    'save',
    'open',
    'export',
  ]) {
    const button = page.locator(`#${id}`);
    assert.ok(await button.getAttribute('aria-label'));
    assert.ok(await button.getAttribute('data-tooltip'));
    assert.equal(await button.locator('svg use').count(), 1);
  }
  await page.locator('#undo').hover();
  assert.equal(
    await page
      .locator('#undo')
      .evaluate((button) => getComputedStyle(button, '::after').visibility),
    'visible',
  );
  assert.equal(
    await page
      .locator('#save')
      .evaluate(
        (button) =>
          button.compareDocumentPosition(document.querySelector('#code-editor')) &
          Node.DOCUMENT_POSITION_PRECEDING,
      ),
    2,
  );
  await page.click('#save');
  await page.locator('#save-dialog').waitFor({ state: 'visible' });
  assert.equal(await page.locator('#save-options').isVisible(), true);
  assert.equal(await page.locator('#overwrite-option').isVisible(), true);
  assert.match(await page.locator('#save-source').textContent(), /내 저장 코드에서 불러옴/);
  await page.click('#cancel-save');
  await page.locator('#save-dialog').waitFor({ state: 'hidden' });
  assert.equal(await page.locator('#save-state').textContent(), '저장됨');
  await page
    .locator('.cm-content')
    .fill(await (await page.request.get(base + '/api/example')).text());
  await page.click('#save');
  await page.locator('#name').fill('브라우저 저장 테스트');
  const initialSource = await page.locator('#code').inputValue();
  const exported = page.waitForEvent('download');
  await page.click('#export');
  const download = await exported;
  assert.equal(download.suggestedFilename(), '브라우저_저장_테스트.js');
  assert.equal(await readFile(await download.path(), 'utf8'), initialSource);
  assert.equal(await page.locator('#save-dialog').isVisible(), true);
  await page.click('#confirm-save');
  await page.locator('#save-dialog').waitFor({ state: 'hidden' });
  await page
    .locator('#save-state')
    .filter({ hasText: /^저장됨$/ })
    .waitFor();
  assert.equal(
    await page.locator('#document-origin').textContent(),
    '내 계정에 저장됨 · 브라우저 저장 테스트',
  );
  assert.equal(await warnsOnExit(), false, 'Saving the current code clears the exit warning');
  assert.equal(await page.locator('#ai-panel').isVisible(), true);
  assert.equal(await page.locator('#toggle-ai').getAttribute('aria-expanded'), 'true');
  assert.equal(
    await page.locator('#toggle-ai').getAttribute('aria-label'),
    '알고리즘 작성 도우미 접기',
  );
  assert.equal(
    await page.locator('#toggle-ai').getAttribute('data-tooltip'),
    '알고리즘 작성 도우미 접기',
  );
  assert.equal(await page.locator('#toggle-ai svg use').getAttribute('href'), '#icon-ai');
  assert.equal((await page.locator('#toggle-ai').textContent()).trim(), '›');
  const maximizeCode = page.locator('#maximize-code');
  const codeBeforeMaximize = await page.locator('#code').inputValue();
  await maximizeCode.click();
  assert.equal(await maximizeCode.getAttribute('aria-pressed'), 'true');
  assert.equal(await maximizeCode.getAttribute('aria-label'), '코드 영역 원래 크기로');
  assert.ok(
    await page.locator('#code-editor').evaluate((container) => {
      const rect = container.getBoundingClientRect();
      return rect.width > innerWidth - 80 && rect.height > innerHeight - 180;
    }),
    'Maximized code editor fills the viewport',
  );
  assert.equal(await page.locator('#code').inputValue(), codeBeforeMaximize);
  await page.keyboard.press('Escape');
  assert.equal(await maximizeCode.getAttribute('aria-pressed'), 'false');
  await maximizeCode.click();
  await maximizeCode.click();
  assert.equal(await maximizeCode.getAttribute('aria-pressed'), 'false');
  await page.locator('#toggle-ai').hover();
  assert.equal(
    await page
      .locator('#toggle-ai')
      .evaluate((button) => getComputedStyle(button, '::after').visibility),
    'visible',
  );
  const openEditorWidth = await page
    .locator('#code-panel')
    .evaluate((panel) => panel.getBoundingClientRect().width);
  assert.equal(await page.locator('#ai-panel').isVisible(), true);
  assert.equal(await page.locator('#code-editor').isVisible(), true);
  assert.equal(
    await page.locator('#ai-panel').evaluate((panel) => {
      const code = document.querySelector('#code-panel').getBoundingClientRect();
      return panel.getBoundingClientRect().left > code.right;
    }),
    true,
  );
  const gripper = page.locator('#resize-ai');
  const initialSidebarWidth = await page
    .locator('.ai-sidebar')
    .evaluate((sidebar) => sidebar.getBoundingClientRect().width);
  const grip = await gripper.boundingBox();
  await page.mouse.move(grip.x + grip.width / 2, grip.y + grip.height / 2);
  await page.mouse.down();
  await page.mouse.move(grip.x + grip.width / 2 - 120, grip.y + grip.height / 2, { steps: 6 });
  await page.mouse.up();
  const draggedWidth = await page
    .locator('.ai-sidebar')
    .evaluate((sidebar) => sidebar.getBoundingClientRect().width);
  assert.ok(draggedWidth > initialSidebarWidth + 90, 'Dragging the grip widens the AI panel');
  assert.ok(
    (await page.locator('#code-panel').evaluate((panel) => panel.getBoundingClientRect().width)) <
      openEditorWidth - 90,
    'The code editor gives space to the AI panel',
  );
  await gripper.focus();
  await gripper.press('ArrowRight');
  const adjustedWidth = Number(await gripper.getAttribute('aria-valuenow'));
  assert.ok(adjustedWidth < draggedWidth, 'The keyboard can narrow the AI panel');
  assert.equal(
    await page.evaluate(() => Number(localStorage.getItem('coinhunter.aiSidebarWidth'))),
    adjustedWidth,
  );
  await page.setViewportSize({ width: 800, height: 1100 });
  await page.waitForTimeout(250);
  assert.equal(
    await page.evaluate(() => {
      const layout = document.querySelector('.editing-layout');
      return (
        document.querySelector('.ai-sidebar').getBoundingClientRect().width <=
        layout.clientWidth - 12 - 340
      );
    }),
    true,
  );
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  await page.setViewportSize({ width: 1550, height: 1100 });
  await page.waitForTimeout(250);
  assert.equal(
    await page.evaluate(
      (width) =>
        Math.abs(document.querySelector('.ai-sidebar').getBoundingClientRect().width - width) < 1,
      adjustedWidth,
    ),
    true,
  );
  await page.click('#toggle-ai');
  assert.equal(await page.locator('#ai-panel').isVisible(), false);
  assert.equal(await page.locator('#toggle-ai').getAttribute('aria-expanded'), 'false');
  assert.equal(
    await page.locator('#toggle-ai').getAttribute('data-tooltip'),
    '알고리즘 작성 도우미 펼치기',
  );
  assert.equal((await page.locator('#toggle-ai').textContent()).trim(), '‹');
  await page.waitForTimeout(220);
  assert.ok(
    await page
      .locator('#code-panel')
      .evaluate((panel, width) => panel.getBoundingClientRect().width > width, openEditorWidth),
  );
  await page.click('#toggle-ai');
  assert.equal(Number(await gripper.getAttribute('aria-valuenow')), adjustedWidth);
  await page.click('#toggle-ai');
  const original = await page.locator('#code').inputValue();
  await page.locator('.cm-content').fill('const broken = ;');
  assert.equal(await warnsOnExit(), true, 'Editing saved code warns on exit');
  await page.click('#validate');
  await page.locator('#code-error').waitFor({ state: 'visible' });
  assert.match(await page.locator('#code-error').textContent(), /1줄 16열/);
  assert.equal(await page.locator('.cm-code-error').count(), 1);
  assert.equal(await page.locator('#validation-details').isVisible(), true);
  assert.match(await page.locator('#validation-report').inputValue(), /검사 단계: 구문 검사/);
  assert.match(await page.locator('#validation-report').inputValue(), /수정 안내:.*마크다운/);
  await page.locator('.cm-content').fill(`class Player {
    initialize() {} getName() { return 'test'; } moveNext() { return -1; }
  } module.exports = { Player };`);
  assert.equal(await page.locator('#validation-details').isVisible(), false);
  await page.click('#validate');
  await page.locator('#validation-status[data-state="error"]').waitFor();
  assert.match(await page.locator('#validation-report').inputValue(), /module.exports = Player;/);
  assert.match(
    await page.locator('#validation-report').inputValue(),
    /module.exports = \{ Player \}/,
  );
  assert.equal(await page.locator('#code-error').isVisible(), false);
  await page
    .locator('.cm-content')
    .fill(original.replace('this.turn++;', '쟁.ㅁㄴㅇ; this.turn++;'));
  await page.click('#validate');
  await page.locator('#code-error').waitFor({ state: 'visible' });
  assert.match(await page.locator('#code-error').textContent(), /선언되지.*쟁/);
  await page
    .locator('.cm-content')
    .fill(original.replace('this.turn++;', 'map.missing.call(); this.turn++;'));
  await page.click('#validate');
  await page.locator('#validation-status[data-state="error"]').waitFor();
  assert.match(await page.locator('#validation-status').textContent(), /moveNext 검사 실패.*예외/);
  assert.match(
    await page.locator('#validation-report').inputValue(),
    /검사 단계: moveNext 샘플 실행/,
  );
  assert.match(await page.locator('#validation-report').inputValue(), /수정 안내: map은 1차원/);
  await page
    .locator('.cm-content')
    .fill(
      original.replace(
        'this.turn++;',
        `debug.print('실패 직전', myPosition); throw new Error('<img src=x onerror=alert(1)> 예제 오류'); this.turn++;`,
      ),
    );
  await page.click('#validate');
  await page.locator('#validation-status[data-state="error"]').waitFor();
  const report = await page.locator('#validation-report').inputValue();
  assert.match(report, /오류: <img src=x onerror=alert\(1\)> 예제 오류/);
  assert.match(report, /debug.print 출력:\n실패 직전/);
  assert.equal(await page.locator('#validation-details img').count(), 0);
  assert.equal(await page.locator('#validation-report').getAttribute('readonly'), '');
  await page.setViewportSize({ width: 390, height: 844 });
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  await page
    .locator('#validation-details')
    .screenshot({ path: 'artifacts/editor-validation-mobile.png' });
  await page.setViewportSize({ width: 1550, height: 1100 });
  // A late error belongs to the checked snapshot, never to a subsequent edit.
  let releaseValidation, enteredValidation;
  const validationEntered = new Promise((resolve) => {
    enteredValidation = resolve;
  });
  const validationGate = new Promise((resolve) => {
    releaseValidation = resolve;
  });
  const delayedValidation = async (route) => {
    const response = await route.fetch();
    enteredValidation();
    await validationGate;
    await route.fulfill({ response });
  };
  await page.route('**/api/algorithms/validate', delayedValidation);
  try {
    await page.click('#validate');
    await validationEntered;
    await page.locator('.cm-content').fill(original + '\n// changed during validation');
  } finally {
    releaseValidation();
    await page.locator('#validate:enabled').waitFor();
    await page.unroute('**/api/algorithms/validate', delayedValidation);
  }
  assert.equal(await page.locator('#validation-details').isVisible(), false);
  assert.equal(await page.locator('#validation-report').inputValue(), '');
  await page.locator('.cm-content').fill(original + '\n// edit');
  assert.equal(await warnsOnExit(), true);
  assert.equal(await page.locator('.cm-code-error').count(), 0);
  assert.equal(await page.locator('#code-error').isVisible(), false);
  assert.equal(await page.locator('#validation-details').isVisible(), false);
  await page.click('#validate');
  await page.locator('#validation-status[data-state="success"]').waitFor();
  assert.match(await page.locator('#validation-status').textContent(), /검사 통과/);
  assert.equal(await page.locator('#validate').isEnabled(), true);
  await page.click('#toggle-ai');
  const templates = page.locator('input[name="strategy-template"]');
  assert.equal(await templates.count(), 11);
  assert.equal(await page.locator('.template-pick small').count(), 0);
  assert.match(await page.locator('.template-pick').first().getAttribute('title'), /코인/);
  assert.equal(await page.locator('#generate').count(), 0);
  await templates.nth(0).check();
  await templates.nth(1).check();
  await templates.nth(2).check();
  assert.equal(await page.locator('#template-count').textContent(), '3 / 3');
  assert.equal(await templates.nth(3).isDisabled(), true);
  assert.equal(await page.locator('#strategy-templates input[type="range"]').count(), 0);
  await page.getByRole('button', { name: '고액 코인 우선순위 올리기' }).click();
  assert.match(
    await page.locator('#template-priorities li').first().textContent(),
    /1순위 · 고액 코인.*가중치 5/,
  );
  await page
    .locator('#template-priorities li')
    .nth(2)
    .dragTo(page.locator('#template-priorities li').nth(1));
  assert.deepEqual(
    await page
      .locator('#template-priorities li')
      .evaluateAll((rows) => rows.map((row) => row.dataset.templateId)),
    ['valuableCoin', 'coinCluster', 'nearestCoin'],
  );
  await page.click('#generate-prompt:enabled');
  const generated = await page.locator('#prompt-preview-text').inputValue();
  for (const text of ['"weight": 5', '"weight": 3', '"weight": 1'])
    assert.ok(generated.includes(text));
  assert.equal(await page.locator('#candidate').count(), 0);
  assert.equal(await warnsOnExit(), true, 'Generating a prompt does not save edited code');
  assert.equal(await page.locator('#code').inputValue(), original + '\n// edit');
  await page.click('#save');
  await page.locator('#save-dialog').waitFor({ state: 'visible' });
  assert.equal(await page.locator('input[name="save-kind"]:checked').inputValue(), 'overwrite');
  await page.click('#confirm-save');
  await page.locator('#save-dialog').waitFor({ state: 'hidden' });
  await page
    .locator('#save-state')
    .filter({ hasText: /^저장됨$/ })
    .waitFor();
  assert.equal(await warnsOnExit(), false, 'Saving edited code clears the exit warning');
  await page.click('#save');
  await page.locator('input[name="save-kind"][value="copy"]').check();
  await page.locator('#name').fill('브라우저 저장 테스트 복사본');
  await page.click('#confirm-save');
  await page.locator('#save-dialog').waitFor({ state: 'hidden' });
  assert.equal(await page.locator('#document-title').textContent(), '브라우저 저장 테스트 복사본');
  assert.equal(
    await page.locator('#document-origin').textContent(),
    '내 계정에 저장됨 · 브라우저 저장 테스트 복사본',
  );
  await page.click('#load-mode');
  await page.locator('#load-panel').waitFor({ state: 'visible' });
  assert.equal(await page.locator('.load-options label').count(), 0);
  assert.equal(
    await page.locator('#import').getAttribute('aria-label'),
    '내 PC에서 JavaScript 파일 가져오기',
  );
  assert.equal(
    await page.locator('#library').evaluate((select) => {
      const saved = select.getBoundingClientRect();
      const local = document.querySelector('#import').getBoundingClientRect();
      return Math.abs(saved.top - local.top) < 1 && Math.abs(saved.height - local.height) < 1;
    }),
    true,
    'Saved-code and PC-file controls align',
  );
  await page.screenshot({ path: 'artifacts/editor-load-modal-desktop.png', fullPage: true });
  assert.equal(await page.locator('#create-workspace').isVisible(), true);
  await page.click('#cancel-load');
  await page.locator('#load-panel').waitFor({ state: 'hidden' });
  assert.equal(await page.locator('#document-title').textContent(), '브라우저 저장 테스트 복사본');
  await page.click('#load-mode');
  await page.locator('#load-panel').waitFor({ state: 'visible' });
  assert.equal(await page.locator('#open').isDisabled(), true);
  await page.locator('#import').setInputFiles({
    name: 'local-test.js',
    mimeType: 'text/javascript',
    buffer: Buffer.from(original),
  });
  await page.click('#open');
  await page.locator('#load-panel').waitFor({ state: 'hidden' });
  assert.equal(await page.locator('#document-title').textContent(), 'local-test');
  assert.equal(
    await page.locator('#document-origin').textContent(),
    '내 PC 파일에서 가져옴 · local-test.js',
  );
  await page.click('#save');
  assert.equal(await page.locator('#save-options').isVisible(), false);
  assert.equal(await page.locator('#overwrite-option').isVisible(), false);
  await page.click('#cancel-save');
  await page.click('#load-mode');
  await page.locator('#load-panel').waitFor({ state: 'visible' });
  await page.locator('#library').selectOption({ label: '브라우저 저장 테스트' });
  await expectNoDialog(() => page.click('#open'));
  await page.locator('#load-panel').waitFor({ state: 'hidden' });
  assert.equal(
    await page.locator('#document-origin').textContent(),
    '내 저장 코드에서 불러옴 · 브라우저 저장 테스트',
  );
  assert.equal(await page.locator('#code').inputValue(), original + '\n// edit');
  await page.click('#save');
  assert.equal(await page.locator('#save-options').isVisible(), true);
  assert.equal(await page.locator('#overwrite-option').isVisible(), true);
  assert.match(
    await page.locator('#save-source').textContent(),
    /내 저장 코드에서 불러옴 · 브라우저 저장 테스트/,
  );
  assert.equal(
    await page.locator('#overwrite-label').textContent(),
    '원본 “브라우저 저장 테스트”에 덮어쓰기',
  );
  assert.equal(await page.locator('input[name="save-kind"]:checked').inputValue(), 'overwrite');
  assert.equal(await page.locator('input[name="save-kind"][value="copy"]').isVisible(), true);
  await page.click('#cancel-save');
  assert.equal(await page.locator('#code-editor').isVisible(), true);
  assert.equal(await page.locator('.testing').isVisible(), false);
  assert.equal(await page.locator('#game').getAttribute('src'), null);
  assert.equal(await page.locator('#writing-view').count(), 0);
  assert.equal(
    await page.locator('#testing-view').getAttribute('aria-label'),
    '현재 코드로 테스트',
  );
  assert.equal(
    await page.locator('#testing-view').getAttribute('data-tooltip'),
    '현재 코드로 테스트',
  );
  assert.equal(
    await page.locator('#testing-view').evaluate((button) => {
      const save = document.querySelector('#save').getBoundingClientRect();
      return button.getBoundingClientRect().right < save.left;
    }),
    true,
    'Play and save buttons sit at opposite ends of the editor footer',
  );
  const game = page.frameLocator('#game');
  await page.click('#testing-view');
  await page.locator('.testing').waitFor({ state: 'visible' });
  await page.locator('#game').waitFor({ state: 'visible' });
  assert.equal(await page.locator('#test').count(), 0);
  assert.equal(await page.locator('.writing').isVisible(), false);
  assert.equal(await page.locator('.testing h2').count(), 0);
  for (const width of [1550, 390]) {
    await page.setViewportSize({ width, height: 1100 });
    assert.equal(
      await page.locator('#test-info').evaluate((description) => {
        const back = document.querySelector('#back-to-editor').getBoundingClientRect();
        const text = description.getBoundingClientRect();
        return text.left >= back.right && text.top < back.bottom && text.bottom > back.top;
      }),
      true,
      `Test description shares the back-button row at ${width}px`,
    );
    await page
      .locator('.testing-header')
      .screenshot({ path: `artifacts/editor-test-header-${width}.png` });
  }
  await page.setViewportSize({ width: 1550, height: 1100 });
  await game.locator('#settings-step').waitFor({ state: 'visible' });
  assert.equal(
    await game.locator('#start-button').evaluate((button) => {
      const board = document.querySelector('.canvas-wrap').getBoundingClientRect();
      return button.getBoundingClientRect().bottom <= board.bottom;
    }),
    true,
    'Test start button fits inside the board',
  );
  assert.equal(await game.locator('#dummy-count').isVisible(), false);
  for (const selector of [
    '#algorithm-file',
    '#character-step',
    '#black-matter',
    '#destroy-walls',
    '#rank-panel',
    '.legend',
  ])
    assert.equal(await game.locator(selector).isVisible(), false);
  await game.locator('input[name="start-slot"][value="3"]').check();
  await page.route('**/api/matches/prepare', async (route) => {
    if (route.request().method() === 'POST')
      await new Promise((resolve) => setTimeout(resolve, 500));
    await route.continue();
  });
  const created = page.waitForResponse(
    (r) => r.url().endsWith('/api/matches/prepare') && r.request().method() === 'POST',
  );
  await game.locator('#start-button').click();
  assert.deepEqual(
    await game.locator('#arena-overlay').evaluate((overlay) => ({
      hidden: overlay.hidden,
      background: getComputedStyle(overlay).backgroundColor,
      countingDown: overlay.classList.contains('counting-down'),
    })),
    { hidden: false, background: 'rgb(12, 20, 32)', countingDown: false },
    'The test board stays covered while the match starts',
  );
  const response = await created;
  assert.equal(response.status(), 201);
  const input = JSON.parse(response.request().headers()['x-coinhunter-options']);
  assert.equal(input.startSlot, 3);
  assert.equal(input.dummyCount, 0);
  assert.equal(input.mode, 'practice');
  assert.equal(input.blackMatter, false);
  assert.equal(input.destroyWalls, false);
  assert.ok(['pengko', 'nyangtami', 'dino', 'lumi'].includes(input.characterId));
  const { id } = await response.json();
  await game.locator('#stop-button').waitFor({ state: 'visible' });
  await page
    .locator('#testing-view[aria-label="진행 중 테스트 보기"]')
    .waitFor({ state: 'attached' });
  await page.click('#back-to-editor');
  assert.equal(await page.locator('.testing').isVisible(), false);
  await page.locator('.cm-content').fill(original + '\n// changed during test');
  await page.locator('#test-code-state').waitFor({ state: 'visible' });
  assert.match(await page.locator('#test-code-state').textContent(), /실행 중인 코드와 다릅니다/);
  await page.click('#testing-view');
  assert.equal(await page.locator('.testing').isVisible(), true);
  assert.equal(
    await game.locator('body').evaluate(() => sessionStorage.getItem('coinhunter-test-match')),
    id,
    'Returning to the test keeps the same running match',
  );
  await game.locator('#debug-output').filter({ hasText: '목표' }).waitFor();
  await game.locator('#log-autoscroll').uncheck();
  assert.equal(await game.locator('#log-autoscroll').isChecked(), false);
  await game.locator('#clear-logs').click();
  assert.equal(await game.locator('#log-count').textContent(), '0 EVENTS');
  await page.waitForTimeout(200);
  assert.equal(await game.locator('#log-count').textContent(), '0 EVENTS');
  await page.request.delete(`${base}/api/matches/${id}`);
  await game.locator('#arena-message strong').filter({ hasText: '테스트 종료' }).waitFor();
  assert.equal(
    await page.locator('#testing-view').getAttribute('aria-label'),
    '현재 코드로 테스트',
  );
  assert.equal(await game.locator('#result-podium').isVisible(), false);
  assert.equal(await game.locator('#map-select').isVisible(), true);
  await page.click('#back-to-editor');
  assert.equal(await page.locator('.testing').isVisible(), false);
  assert.equal(await page.locator('.writing').isVisible(), true);
  await page.locator('.cm-content').fill(original + '\n// next test');
  await page.locator('#test-code-state').waitFor({ state: 'visible' });
  assert.match(
    await page.locator('#test-code-state').textContent(),
    /플레이 버튼을 눌러 다시 테스트/,
  );
  await page.click('#testing-view');
  await page.locator('#test-code-state').waitFor({ state: 'hidden' });
  await game.locator('#settings-step').waitFor({ state: 'visible' });
  await page.click('#back-to-editor');
  await page.locator('.cm-content').fill(original + '\n// edit');
  await page.locator('#test-code-state').waitFor({ state: 'visible' });
  await mkdir('artifacts', { recursive: true });
  await page.screenshot({ path: 'artifacts/editor-desktop.png', fullPage: true });
  await page.setViewportSize({ width: 390, height: 900 });
  assert.equal(
    await page.locator('header h1').evaluate((title) => {
      const box = title.getBoundingClientRect();
      const nav = document.querySelector('.header-nav').getBoundingClientRect();
      return Math.abs((box.left + box.right) / 2 - innerWidth / 2) < 1 && box.top > nav.bottom;
    }),
    true,
    'Mobile workbench title remains centered below navigation',
  );
  assert.equal(
    await page
      .locator('#new')
      .evaluate(
        (button) =>
          button.getBoundingClientRect().bottom <
          document.querySelector('#load-mode').getBoundingClientRect().top,
      ),
    true,
  );
  if ((await page.locator('#toggle-ai').getAttribute('aria-expanded')) === 'false')
    await page.click('#toggle-ai');
  assert.equal(await page.locator('#ai-panel').isVisible(), true);
  assert.equal(await page.locator('#resize-ai').isVisible(), false);
  assert.equal(await page.locator('#code-editor').isVisible(), true);
  assert.equal(
    await page.locator('#testing-view').evaluate((button) => {
      const save = document.querySelector('#save').getBoundingClientRect();
      return button.getBoundingClientRect().right < save.left;
    }),
    true,
    'Play and save buttons remain separated on mobile',
  );
  assert.equal(
    await page.locator('#ai-panel').evaluate((panel) => {
      const code = document.querySelector('#code-panel').getBoundingClientRect();
      return panel.getBoundingClientRect().bottom <= code.top;
    }),
    true,
  );
  await maximizeCode.click();
  assert.ok(
    await page.locator('#code-panel').evaluate((panel) => {
      const rect = panel.getBoundingClientRect();
      return rect.top <= 8 && rect.bottom >= innerHeight - 8;
    }),
    'Mobile code panel fills the viewport when maximized',
  );
  assert.ok(
    await page
      .locator('#code-editor')
      .evaluate((container) => container.getBoundingClientRect().height > innerHeight / 2),
    'The mobile code editor gets most of the usable screen',
  );
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  await maximizeCode.click();
  await page.click('#load-mode');
  await page.locator('#load-panel').waitFor({ state: 'visible' });
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  await page.screenshot({ path: 'artifacts/editor-load-modal-mobile.png', fullPage: true });
  await page.click('#cancel-load');
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  await page.screenshot({ path: 'artifacts/editor-mobile.png', fullPage: true });
  await page.locator('#prompt').fill('이전 요청 내용');
  async function createDocument() {
    await page.click('#new');
    await page.fill('#new-name', '새 알고리즘');
    await page.click('#confirm-new');
    await page.locator('#new-dialog').waitFor({ state: 'hidden' });
  }
  await createDocument();
  assert.equal(await page.locator('#document-title').textContent(), '새 알고리즘');
  assert.equal(await warnsOnExit(), false, 'A newly saved document does not warn on exit');
  const blank = await page.locator('#code').inputValue();
  assert.match(blank, /initialize\(myNumber, column, row\) \{\s*\}/);
  assert.match(blank, /getName\(\) \{\s*return '새 알고리즘';/);
  assert.match(blank, /moveNext\(map, myPosition, items\) \{\s*return -1;/);
  assert.equal(await page.locator('#prompt').inputValue(), '');
  assert.equal(await page.locator('#template-count').textContent(), '0 / 3');
  assert.equal(await page.locator('#generate-prompt').isDisabled(), true);
  assert.equal(await page.locator('#test-code-state').isVisible(), false);
  await expectNoDialog(createDocument);
  assert.equal(await page.locator('#code').inputValue(), blank);
  await page.locator('.cm-content').fill(blank + '\n// modified');
  page.once('dialog', (dialog) => {
    assert.match(dialog.message(), /미저장 변경/);
    void dialog.accept('버리기');
  });
  await createDocument();
  assert.equal(await page.locator('#code').inputValue(), blank);
  await page.click('#undo');
  assert.equal(await page.locator('#code').inputValue(), blank);
  await page.click('#save');
  assert.equal(await page.locator('#overwrite-option').isVisible(), true);
  await page.click('#cancel-save');
  const second = await browser.newPage();
  await second.goto(base + '/editor');
  await second.waitForURL(/\/signin\?next=%2Feditor/);
  await second.locator('#authenticate:enabled').waitFor();
  await second.click('#authenticate');
  await second.waitForSelector('#library option[value]:not([value=""])', { state: 'attached' });
  assert.ok((await second.locator('#library').textContent()).includes('브라우저 저장 테스트'));
  const libraryResponse = await second.request.get(base + '/api/algorithms');
  const editable = (await libraryResponse.json()).algorithms.find(
    (item) => item.name === '브라우저 저장 테스트',
  );
  assert.ok(editable);
  const expectedCode = await (
    await second.request.get(base + `/api/algorithms/${editable.id}/source`)
  ).text();
  await second.goto(base + '/game');
  await second.getByRole('button', { name: '내 코드 불러오기' }).click();
  await second
    .locator(`#saved-current option[value="${editable.id}"]`)
    .waitFor({ state: 'attached' });
  assert.equal(await second.locator('#edit-selected-algorithm').isDisabled(), true);
  await second.locator('#saved-current').selectOption(editable.id);
  await second.locator('#submit-saved-code').click();
  await second.locator('#file-label').filter({ hasText: editable.name }).waitFor();
  assert.equal(await second.locator('#edit-selected-algorithm').isEnabled(), true);
  const gameFileChooser = second.waitForEvent('filechooser');
  await second.getByRole('button', { name: '로컬에서 불러오기' }).click();
  await (await gameFileChooser).setFiles('backend/node/examples/nearest-coin.js');
  assert.equal(await second.locator('#edit-selected-algorithm').isDisabled(), true);
  await second.getByRole('button', { name: '내 코드 불러오기' }).click();
  await second.locator('#saved-current').selectOption(editable.id);
  await second.locator('#submit-saved-code').click();
  await second.locator('#file-label').filter({ hasText: editable.name }).waitFor();
  await second.locator('#edit-selected-algorithm').click();
  await second.waitForURL(base + `/editor?algorithmId=${editable.id}`);
  await second.locator('#document-title').filter({ hasText: editable.name }).waitFor();
  assert.equal(await second.locator('#code').inputValue(), expectedCode);
  assert.match(await second.locator('#document-origin').textContent(), /저장/);
  assert.equal(
    await second.evaluate(() => {
      const event = new Event('beforeunload', { cancelable: true });
      dispatchEvent(event);
      return event.defaultPrevented;
    }),
    false,
  );
  await second.locator('#save').click();
  assert.equal(await second.locator('#overwrite-option').isVisible(), true);
  await second.locator('#cancel-save').click();
  const guest = await browser.newPage({ viewport: { width: 390, height: 850 } });
  await guest.goto(base + '/signin?next=https%3A%2F%2Fevil.example');
  await guest.locator('#authenticate:enabled').waitFor();
  assert.ok((await guest.locator('#destination').textContent()).includes('홈 화면'));
  assert.equal(
    await guest.evaluate(() => document.documentElement.scrollWidth <= innerWidth),
    true,
  );
  await guest.click('#authenticate');
  await guest.waitForURL(base + '/');
  await guest.locator('button#go-editor').waitFor();
  await guest.screenshot({ path: 'artifacts/entry-mobile.png', fullPage: true });
  guest.once('dialog', (dialog) => dialog.accept());
  await guest.click('#account-bar button');
  await guest.waitForURL(base + '/signin');
  assert.deepEqual(errors, []);
  console.log(
    'Authoring smoke passed: login, save, strategy prompt generation, simplified solo test, mobile, second session.',
  );
} finally {
  await browser.close();
  await close();
  await rm(dir, { recursive: true, force: true });
}
