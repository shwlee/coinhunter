import assert from 'node:assert/strict';
import { resolve } from 'node:path';
import { readFile, writeFile } from 'node:fs/promises';
import { chromium } from 'playwright-core';

process.env.COINHUNTER_BUILD_ROOT ||= 'artifacts/language-prompts-build';
process.env.Backend__Languages__JavaScriptEnabled = 'true';
process.env.Backend__Languages__CSharpBetaEnabled = 'true';
process.env.Backend__CSharpValidation__HostAssembly = resolve(
  process.env.COINHUNTER_BUILD_ROOT,
  'bin/CoinHunter.CSharp.Host/debug/CoinHunter.CSharp.Host.dll',
);
const { launchSplit } = await import('./backend-integration.js');
const { dotnetEnvironment } = await import('./backend-tools.js');
const app = await launchSplit();
const user = app.client(),
  guest = app.client();
const json = (value) => ({
  method: 'POST',
  headers: { 'content-type': 'application/json' },
  body: JSON.stringify(value),
});
const expect = (response, status) => {
  assert.equal(response.status, status, response.text);
  return response.body;
};
const login = () => user('/api/auth/mock', json({ email: 'admin@company.test' }));
const proof = {
  at: new Date().toISOString(),
  externalAiUsed: false,
  directory: app.directory,
  checks: [],
};
let browser;
try {
  expect(await guest('/api/algorithm-assistant/contract?language=csharp'), 401);
  expect(await login(), 200);
  expect(await user('/api/algorithm-assistant/contract?language=python'), 400);
  const js = expect(await user('/api/algorithm-assistant/contract'), 200);
  const cs = expect(await user('/api/algorithm-assistant/contract?language=csharp'), 200);
  proof.profile = cs.limits.profile;
  assert.equal(js.language, 'javascript');
  assert.equal(cs.language, 'csharp');
  assert.notEqual(js.contentVersion, cs.contentVersion);
  assert.match(cs.promptContext.fullRules, /500ms/);
  assert.equal(cs.promptContext.fullRules.includes('QuickJS guest heap'), false);
  const preflight = expect(
    await user('/api/algorithms/validate?language=csharp', {
      method: 'POST',
      headers: { 'content-type': 'text/plain' },
      body: cs.promptContext.starterSource,
    }),
    200,
  );
  assert.equal(preflight.ok, true);
  assert.equal(preflight.calls, 36);
  proof.checks.push('authenticated language contracts and actual C# starter preflight: 36 calls');

  async function restart(jsEnabled, csEnabled) {
    for (const host of [...app.hosts].reverse()) await app.stopHost(host);
    dotnetEnvironment.Backend__Languages__JavaScriptEnabled = String(jsEnabled);
    dotnetEnvironment.Backend__Languages__CSharpBetaEnabled = String(csEnabled);
    await app.launch('CoinHunter.Execution.Host', app.execution.port);
    await app.launch('CoinHunter.Operations.Api', app.operations.port);
    expect(await login(), 200);
  }
  await restart(false, true);
  const caps = expect(await user('/api/languages'), 200);
  assert.equal(caps.languages.find((item) => item.id === 'javascript').enabled, false);
  assert.equal(caps.languages.find((item) => item.id === 'csharp').enabled, true);
  for (const route of ['/api/algorithm-assistant/contract', '/api/example'])
    expect(await user(route), 503);
  const sampleJs = await readFile('backend/node/examples/nearest-coin.js', 'utf8');
  expect(
    await user('/api/algorithms/validate?language=javascript', {
      method: 'POST',
      headers: { 'content-type': 'text/plain' },
      body: sampleJs,
    }),
    503,
  );
  expect(
    await user('/api/algorithms?name=disabled-js&language=javascript', {
      method: 'POST',
      headers: { 'content-type': 'text/plain' },
      body: sampleJs,
    }),
    503,
  );
  proof.checks.push('JavaScript disabled in capability, prompt, sample, validate and save APIs');

  browser = await chromium.launch({
    executablePath:
      process.env.COINHUNTER_BROWSER ||
      'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
    headless: true,
  });
  const page = await browser.newPage({ viewport: { width: 1440, height: 1000 } });
  const errors = [];
  page.on('pageerror', (error) => errors.push(error.message));
  const base = `http://127.0.0.1:${app.publicPort}`;
  await page.goto(base + '/signin');
  await page.locator('#authenticate:enabled').waitFor();
  await page.selectOption('#identity', 'admin@company.test');
  await page.click('#authenticate');
  await page.waitForURL(base + '/');
  await page.goto(base + '/editor');
  await page.locator('#workbench').waitFor({ state: 'visible' });
  assert.equal(await page.locator('#algorithm-language').textContent(), 'C#');
  await page.click('#new');
  assert.equal(
    await page
      .locator('#new-language option[value=javascript]')
      .evaluate((option) => option.disabled),
    true,
  );
  await page.click('#cancel-new');
  await page.check('input[name=strategy-template][value=nearestCoin]');
  await page.click('#generate-prompt');
  const prompt = await page.locator('#prompt-preview-text').inputValue();
  assert.match(prompt, /C# 알고리즘 작성 요청/);
  assert.match(prompt, /public int MoveNext/);
  assert.equal(prompt.includes('```javascript'), false);
  const samplePath =
    process.env.COINHUNTER_CSHARP_TEST_SOURCE || 'backend/samples/csharp/nearest-coin.cs';
  proof.sourceFixture = samplePath;
  const sampleCs = await readFile(samplePath, 'utf8');
  // External AI output is intentionally a known compliant source fixture.
  await page.locator('.cm-content').fill(sampleCs);
  await page.click('#validate');
  await page.locator('#validation-status[data-state=success]').waitFor({ timeout: 120000 });
  await page.click('#testing-view');
  const frame = page.frameLocator('#game');
  await frame.locator('#start-button:enabled').waitFor({ timeout: 120000 });
  const created = page.waitForResponse(
    (response) =>
      response.url().endsWith('/api/matches/prepare') && response.request().method() === 'POST',
    { timeout: 180000 },
  );
  await frame.locator('#start-button').click();
  const result = await created;
  assert.equal(result.status(), 201, await result.text());
  const matchId = (await result.json()).id;
  await frame.locator('#test-score').waitFor({ state: 'visible', timeout: 20000 });
  await frame.locator('#test-score-value').filter({ hasText: /[1-9]/ }).waitFor({ timeout: 30000 });
  proof.observedScore = Number(await frame.locator('#test-score-value').textContent());
  assert.ok(proof.observedScore > 0);
  assert.equal((await page.request.delete(base + '/api/matches/' + matchId)).status(), 200);
  assert.deepEqual(errors, []);
  proof.checks.push(
    'actual browser C# default, language-specific strategy prompt, compiler check and test game',
  );
  await browser.close();
  browser = null;

  await restart(true, false);
  expect(await user('/api/algorithm-assistant/contract?language=csharp'), 503);
  expect(await user('/api/algorithm-assistant/contract'), 200);
  proof.checks.push('disabled C# contract rejected while JavaScript remains available');
  await restart(false, false);
  const disabled = expect(await user('/api/languages'), 200);
  assert.ok(disabled.languages.every((item) => item.enabled === false));
  proof.checks.push('both languages can be disabled without advertising an enabled language');
  await writeFile(
    process.env.COINHUNTER_LANGUAGE_PROMPTS_REPORT || 'artifacts/language-prompts-smoke.json',
    JSON.stringify({ ...proof, passed: true }, null, 2),
  );
  console.log(
    'Language prompts: ' +
      proof.checks.length +
      ' integration groups passed; actual C# preflight and browser test game, no external AI.',
  );
} finally {
  await browser?.close();
  await app.close({ keep: true });
}
