import assert from 'node:assert/strict';
import http from 'node:http';
import { randomUUID } from 'node:crypto';
import { readFile, mkdir, writeFile } from 'node:fs/promises';
import { chromium } from 'playwright-core';
import { createFrontendServer } from '../../frontend/server/frontend-server.js';
import { freePort } from './backend-integration.js';

// Browser component test with an in-memory Operations double. No compiler,
// game engine, OAuth provider or real account data is involved.
const content = JSON.parse(await readFile('backend/contracts/generated/game-content.json', 'utf8'));
const sample = await readFile('backend/samples/csharp/nearest-coin.cs', 'utf8');
const algorithms = new Map();
let csharpEnabled = false,
  invalid = false,
  validationLanguage = null,
  storedLanguage = null;
let heldCSharpContract = null,
  csharpContractRequested = null;
let csharpContractKey = 'csharp';
const mock = http.createServer(async (req, res) => {
  try {
    const url = new URL(req.url, 'http://127.0.0.1');
    const json = (value, status = 200) => {
      res.writeHead(status, { 'content-type': 'application/json' });
      res.end(JSON.stringify(value));
    };
    if (url.pathname === '/api/session')
      return json({ user: { id: randomUUID(), email: 'component@company.test', role: 'user' } });
    if (url.pathname === '/api/languages')
      return json({
        contractVersion: 1,
        languages: [
          { id: 'javascript', enabled: true },
          { id: 'csharp', enabled: csharpEnabled, requiresLogin: true },
        ],
      });
    if (url.pathname === '/api/algorithm-assistant/contract') {
      if (url.searchParams.get('language') === 'csharp') {
        csharpContractRequested?.();
        if (heldCSharpContract) await heldCSharpContract;
        return json(content.contracts[csharpContractKey]);
      }
      return json(content.contract);
    }
    if (url.pathname === '/api/maps')
      return json({ maps: content.samples.map((item) => item.document) });
    if (url.pathname === '/api/history') return json({ history: [] });
    if (url.pathname === '/api/algorithms' && req.method === 'GET')
      return json({ algorithms: [...algorithms.values()].map(({ source, ...item }) => item) });
    if (url.pathname === '/api/algorithms/validate') {
      validationLanguage = url.searchParams.get('language');
      req.resume();
      if (invalid === 'runtime')
        return json(
          {
            error: '배열 인덱스를 확인하세요.',
            diagnostic: {
              stage: 'moveNext',
              detail: {
                code: 'AX002',
                phase: 'moveNext',
                status: 'exception',
                line: null,
                column: null,
                runtime: {
                  errorType: 'IndexOutOfRangeException',
                  message: '배열 인덱스를 확인하세요.',
                  lastGuardLine: 2,
                  lastGuardColumn: 3,
                  logs: ['배열 확인'],
                  droppedLogs: 22,
                  truncatedLogs: 8,
                  reuseAllowed: false,
                },
              },
            },
          },
          400,
        );
      if (invalid === 'many')
        return json(
          {
            error: '컴파일 검사 실패',
            diagnostic: {
              stage: 'compile',
              totalDiagnostics: 500,
              omittedDiagnostics: 480,
              truncatedMessages: 1,
              details: Array.from({ length: 20 }, (_, i) => ({
                code: 'AR002',
                message: '승인되지 않은 속성',
                line: i + 1,
                column: 1,
              })),
            },
          },
          400,
        );
      return invalid
        ? json(
            {
              error: 'C# 작성 규약 또는 컴파일 검사에 실패했습니다.',
              diagnostic: {
                stage: 'compile',
                details: [
                  { code: 'AX001', message: 'Invalid member declaration', line: 2, column: 3 },
                ],
              },
            },
            400,
          )
        : json({ ok: true, calls: 36 });
    }
    if (/^\/api\/algorithms\/[a-f0-9-]+\/source$/.test(url.pathname)) {
      const item = algorithms.get(url.pathname.split('/')[3]);
      const { source, ...metadata } = item;
      res.writeHead(200, {
        'content-type': 'text/plain',
        'x-coinhunter-metadata': encodeURIComponent(JSON.stringify(metadata)),
      });
      return res.end(source);
    }
    const algorithmId = url.pathname.match(/^\/api\/algorithms\/([a-f0-9-]+)$/)?.[1];
    if (
      (url.pathname === '/api/algorithms' && req.method === 'POST') ||
      (algorithmId && req.method === 'PUT')
    ) {
      let source = '';
      for await (const chunk of req) source += chunk;
      storedLanguage = url.searchParams.get('language');
      const previous = algorithms.get(algorithmId);
      const item = {
        id: algorithmId ?? randomUUID(),
        name: url.searchParams.get('name'),
        revision: (previous?.revision ?? 0) + 1,
        language: storedLanguage,
        source,
        validation: { state: 'passed', message: '저장됨 · C# 코드 검사 통과' },
      };
      algorithms.set(item.id, item);
      const { source: ignored, ...metadata } = item;
      return json(metadata, previous ? 200 : 201);
    }
    json({ error: 'Component endpoint not implemented' }, 404);
  } catch (error) {
    res.writeHead(500);
    res.end(String(error));
  }
});
let web, browser;
try {
  await new Promise((resolve) => mock.listen(0, '127.0.0.1', resolve));
  const port = await freePort();
  const base = `http://127.0.0.1:${port}`;
  web = createFrontendServer({
    operationsUrl: `http://127.0.0.1:${mock.address().port}`,
    publicUrl: base,
  });
  await new Promise((resolve) => web.server.listen(port, '127.0.0.1', resolve));
  browser = await chromium.launch({
    executablePath:
      process.env.COINHUNTER_BROWSER ||
      'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
    headless: true,
  });
  const page = await browser.newPage({ viewport: { width: 1440, height: 1000 } });
  const errors = [];
  page.on('pageerror', (error) => errors.push(error.message));
  page.on('dialog', (dialog) => dialog.accept('버리기'));
  async function createDocument(language, name = '새 알고리즘') {
    await page.click('#new');
    await page.selectOption('#new-language', language);
    await page.fill('#new-name', name);
    await page.click('#confirm-new');
    await page.locator('#new-dialog').waitFor({ state: 'hidden' });
  }
  await page.goto(base + '/editor');
  await page.locator('#workbench').waitFor({ state: 'visible' });
  await page.click('#new');
  assert.equal(
    await page.locator('#new-language option[value=csharp]').evaluate((option) => option.disabled),
    true,
    await page.locator('#new-language').innerHTML(),
  );
  assert.equal(
    await page.locator('#new-language option[value=csharp]').textContent(),
    'C# · 사용 불가',
  );
  await page.click('#cancel-new');
  csharpEnabled = true;
  await page.goto(base + '/#codes');
  await page.locator('#workspace-body .empty [data-new-algorithm]').click();
  await page.selectOption('#new-language', 'csharp');
  await page.fill('#new-name', 'C# 새 알고리즘');
  await page.click('#confirm-new');
  await page.waitForURL(/\/editor\?algorithmId=[a-f0-9-]+$/);
  await page.locator('#workbench').waitFor({ state: 'visible' });
  const csharpId = new URL(page.url()).searchParams.get('algorithmId');
  assert.equal(await page.locator('#document-title').textContent(), 'C# 새 알고리즘');
  assert.equal(algorithms.get(csharpId).language, 'csharp');
  assert.equal(await page.locator('#algorithm-language').textContent(), 'C#');
  assert.equal(await page.locator('select#algorithm-language').count(), 0);
  assert.doesNotMatch(await page.locator('#language-status').textContent(), /베타/);
  await page.locator('.cm-content[aria-label="C# 알고리즘 코드"]').waitFor();
  assert.match(await page.locator('.cm-content').innerText(), /public int MoveNext/);
  const search = page.locator('#search');
  await search.fill('MoveNext');
  await search.press('Enter');
  assert.equal(
    await page.locator('#code').evaluate((code) => code.selectionEnd),
    (await page.locator('#code').inputValue()).indexOf('MoveNext') + 'MoveNext'.length,
  );
  assert.equal(await page.locator('.ai-sidebar').isVisible(), true);
  await page.locator('#retry-prompt-contract:enabled').waitFor();
  await page.check('input[name=strategy-template][value=valuableCoin]');
  await page.click('#generate-prompt');
  const csharpPrompt = await page.locator('#prompt-preview-text').inputValue();
  assert.match(csharpPrompt, /C# 알고리즘 작성 요청/);
  assert.match(csharpPrompt, /public int MoveNext\(int\[\] map, int myPosition, int\[\] items\)/);
  assert.match(csharpPrompt, /32MiB/);
  assert.equal(csharpPrompt.includes('```javascript'), false);
  await page.click('#language-rules-button');
  assert.match(
    await page.locator('#csharp-restrictions-notice').textContent(),
    /코드 검사를 통과할 수 없습니다.*오류 이유/,
  );
  assert.doesNotMatch(
    await page.locator('#language-rules').textContent(),
    /csharp-restricted-c1-v5|csharp-policy-reset-v1|실행 프로필|전역 public class Player/,
  );
  assert.equal(await page.locator('#csharp-recommendations').count(), 0);
  assert.match(
    await page.locator('#csharp-restrictions').textContent(),
    /500ms.*32MiB.*1,048,576.*65,536/,
  );
  assert.match(
    await page.locator('#csharp-restrictions').textContent(),
    /static 필드나 속성.*재귀/,
  );
  csharpContractKey = 'csharpPolicy';
  const rulesBeforeRefresh = await page.locator('#csharp-restrictions').textContent();
  const followUpPosition = () =>
    page.locator('#prompt-conversation-mode').evaluate((element) => element.offsetTop);
  let releaseRulesRefresh;
  heldCSharpContract = new Promise((resolve) => (releaseRulesRefresh = resolve));
  const beforeRefresh = await followUpPosition();
  await page.click('#retry-prompt-contract');
  try {
    assert.equal(await page.locator('#retry-prompt-contract').isDisabled(), true);
    assert.equal(await page.locator('#csharp-restrictions').textContent(), rulesBeforeRefresh);
    assert.equal(await followUpPosition(), beforeRefresh);
  } finally {
    releaseRulesRefresh();
    heldCSharpContract = null;
  }
  await page.locator('#language-rules[data-profile="csharp-policy-reset-v1"]').waitFor();
  assert.match(
    await page.locator('#prompt-contract-status').textContent(),
    /작성 규칙이 바뀌었습니다/,
  );
  assert.equal(
    (await page.locator('#csharp-restrictions').textContent()).includes('static 필드나 속성'),
    false,
  );
  csharpContractKey = 'csharp';
  await page.click('#retry-prompt-contract');
  await page.locator('#language-rules[data-profile="csharp-restricted-c1-v5"]').waitFor();
  await page.click('#language-rules-button');
  await page.setViewportSize({ width: 390, height: 844 });
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  await page.setViewportSize({ width: 1440, height: 1000 });
  await page.selectOption('#prompt-purpose', 'modify');
  assert.equal(await page.locator('#prompt-include-source').isEnabled(), false);
  await page.selectOption('#prompt-purpose', 'generate');
  await page.locator('.cm-content').fill('public class Player {\n  broken declaration\n}');
  invalid = true;
  await page.click('#validate');
  await page.locator('#code-error').waitFor({ state: 'visible' });
  assert.equal(validationLanguage, 'csharp');
  assert.match(await page.locator('#code-error').textContent(), /2줄 3열/);
  assert.match(
    await page.locator('#validation-report').inputValue(),
    /AX001.*Invalid member declaration/,
  );
  invalid = 'runtime';
  await page.locator('.cm-content').fill(sample);
  await page.click('#validate');
  await page.waitForFunction(() =>
    document.getElementById('validation-report').value.includes('IndexOutOfRangeException'),
  );
  const runtimeReport = await page.locator('#validation-report').inputValue();
  for (const text of [
    '배열 인덱스',
    '마지막 실행 확인: 2줄 3열',
    '재사용 불가',
    'Debug.Print',
    '배열 확인',
    '22개',
    '8개',
  ])
    assert.ok(runtimeReport.includes(text), text);
  assert.equal(await page.locator('#code-error').isVisible(), false);
  invalid = 'many';
  await page.click('#validate');
  await page.waitForFunction(() =>
    document.getElementById('validation-report').value.includes('480개 생략'),
  );
  assert.match(await page.locator('#validation-report').inputValue(), /500개 중 20개 표시/);
  assert.equal(await page.locator('#code').inputValue(), sample);
  invalid = false;
  await page.locator('.cm-content').fill(sample);
  await page.click('#save');
  await page.fill('#name', 'component C#');
  await page.click('#confirm-save');
  await page.locator('#save-dialog').waitFor({ state: 'hidden' });
  assert.equal(storedLanguage, 'csharp');
  assert.equal(await page.locator('#save-state').textContent(), '저장됨');
  assert.equal(algorithms.get(csharpId).revision, 2);
  await createDocument('javascript');
  await page.click('#load-mode');
  await page.selectOption('#library', csharpId);
  await page.click('#open');
  await page.locator('#load-panel').waitFor({ state: 'hidden' });
  assert.equal(await page.locator('#algorithm-language').textContent(), 'C#');
  assert.match(await page.locator('.cm-content').innerText(), /C# nearest coin/);
  await page.click('#save');
  const download = page.waitForEvent('download');
  await page.click('#export');
  assert.match((await download).suggestedFilename(), /\.cs$/);
  await page.click('#cancel-save');
  await page.click('#testing-view');
  const frame = page.frameLocator('#game');
  await frame.locator('#start-button:enabled').waitFor();
  assert.match(await frame.locator('#algorithm-language-status').textContent(), /C#/);
  assert.equal(await frame.locator('#file-step').isVisible(), false);
  await page.click('#back-to-editor');
  await createDocument('javascript');
  await page.locator('.cm-content[aria-label="JavaScript 알고리즘 코드"]').waitFor();
  assert.equal(await page.locator('.ai-sidebar').isVisible(), true);
  await page.evaluate(() => {
    const original = File.prototype.text;
    window.__heldImports = {};
    File.prototype.text = function () {
      if (!this.name.startsWith('slow-')) return original.call(this);
      const file = this;
      return new Promise((resolve) => {
        window.__heldImports[file.name] = async () => resolve(await original.call(file));
      });
    };
  });
  const releaseImport = async (name) =>
    page.evaluate(async (file) => {
      await window.__heldImports[file]();
      await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)));
    }, name);
  await page.click('#load-mode');
  await page.setInputFiles('#import', {
    name: 'slow-cancelled.cs',
    mimeType: 'text/plain',
    buffer: Buffer.from('public class Player { int STALE; }'),
  });
  await page.click('#open');
  await page.waitForFunction(() => window.__heldImports['slow-cancelled.cs']);
  await page.click('#cancel-load');
  await createDocument('csharp');
  await page.locator('.cm-content').fill('public class Player { int USER_UNSAVED_EDIT; }');
  await releaseImport('slow-cancelled.cs');
  assert.match(await page.locator('.cm-content').innerText(), /USER_UNSAVED_EDIT/);
  await page.click('#load-mode');
  await page.setInputFiles('#import', {
    name: 'slow-older.cs',
    mimeType: 'text/plain',
    buffer: Buffer.from('public class Player { int OLDER_IMPORT; }'),
  });
  await page.click('#open');
  await page.waitForFunction(() => window.__heldImports['slow-older.cs']);
  await page.setInputFiles('#import', {
    name: 'newer.cs',
    mimeType: 'text/plain',
    buffer: Buffer.from('public class Player { int NEWER_IMPORT; }'),
  });
  await page.click('#open');
  await page.locator('#load-panel').waitFor({ state: 'hidden' });
  await releaseImport('slow-older.cs');
  assert.match(await page.locator('.cm-content').innerText(), /NEWER_IMPORT/);
  await page.click('#load-mode');
  await page.setInputFiles('#import', {
    name: 'slow-edited.cs',
    mimeType: 'text/plain',
    buffer: Buffer.from('public class Player { int LATE_IMPORT; }'),
  });
  await page.click('#open');
  await page.waitForFunction(() => window.__heldImports['slow-edited.cs']);
  await page.evaluate(() => {
    const code = document.getElementById('code');
    code.value = 'public class Player { int ASYNC_EDIT; }';
    code.dispatchEvent(new Event('input'));
  });
  await releaseImport('slow-edited.cs');
  assert.match(await page.locator('.cm-content').innerText(), /ASYNC_EDIT/);
  assert.match(await page.locator('#load-error').textContent(), /문서가 변경/);
  await page.click('#cancel-load');
  await createDocument('javascript');
  await page.locator('#retry-prompt-contract:enabled').waitFor();
  let releaseContract;
  heldCSharpContract = new Promise((resolve) => {
    releaseContract = resolve;
  });
  const contractRequested = new Promise((resolve) => {
    csharpContractRequested = resolve;
  });
  await createDocument('csharp');
  await contractRequested;
  assert.equal(await page.locator('#generate-prompt').isDisabled(), true);
  await createDocument('javascript');
  await page.locator('#retry-prompt-contract:enabled').waitFor();
  assert.equal(await page.locator('#prompt-preview-text').inputValue(), '');
  assert.equal(await page.locator('#prompt-mode-new').isChecked(), true);
  const lateResponse = page.waitForResponse((response) =>
    response.url().includes('/api/algorithm-assistant/contract?language=csharp'),
  );
  releaseContract();
  await lateResponse;
  heldCSharpContract = null;
  csharpContractRequested = null;
  await page.fill('#prompt', '가까운 코인을 찾아 주세요.');
  await page.click('#generate-prompt');
  const javascriptPrompt = await page.locator('#prompt-preview-text').inputValue();
  assert.match(javascriptPrompt, /JavaScript 알고리즘 작성 요청/);
  assert.equal(javascriptPrompt.includes('```csharp'), false);
  assert.match(await page.locator('#prompt-language-help').textContent(), /JavaScript/);
  assert.deepEqual(errors, []);
  await mkdir('artifacts/csharp-user-components', { recursive: true });
  await writeFile(
    'artifacts/csharp-user-components/editor.json',
    JSON.stringify(
      {
        passed: true,
        finalAcceptance: false,
        operations: 'in-memory-test-double',
        actualGameStarted: false,
        checks: [
          'disabled capability',
          'C# editor mode and visible prompt assistant',
          'C# full prompt and language-specific empty source detection',
          'C# language toolbar fits mobile width',
          'diagnostic source position',
          'runtime exception and bounded Debug.Print feedback without false source marker',
          'large diagnostic omission feedback preserves editor source',
          'language save/load',
          '.cs export',
          'iframe language handoff',
          'JS editor restoration',
          'cancelled import preserves new document edits',
          'older import cannot overwrite latest file selection',
          'in-flight import preserves concurrent code edit',
          'late C# contract cannot overwrite newer JavaScript document rules',
          'essential restrictions without collection catalogues or recommendations',
        ],
        errors,
      },
      null,
      2,
    ),
  );
  console.log(
    'C# editor component smoke: 16 scenarios passed; test doubles only, actual game and final acceptance not run.',
  );
} finally {
  await browser?.close();
  await web?.close();
  mock.closeAllConnections();
  await new Promise((resolve) => mock.close(resolve));
}
