import assert from 'node:assert/strict';
import { readFile, writeFile } from 'node:fs/promises';
import { resolve, join } from 'node:path';
import { chromium } from 'playwright-core';

process.env.COINHUNTER_BUILD_ROOT ||= 'artifacts/csharp-policy-final-build';
process.env.Backend__Languages__CSharpBetaEnabled = 'true';
process.env.Backend__Languages__CSharpPolicyEnabled = 'true';
process.env.Backend__CSharpValidation__Enabled = 'true';
process.env.Backend__CSharpValidation__HostAssembly = resolve(
  process.env.COINHUNTER_BUILD_ROOT,
  'bin/CoinHunter.CSharp.Host/debug/CoinHunter.CSharp.Host.dll',
);
const { launchSplit, request } = await import('./backend-integration.js');
const { dotnetEnvironment } = await import('./backend-tools.js');
const app = await launchSplit();
const base = `http://127.0.0.1:${app.publicPort}`;
const checks = [];
const proof = { at: new Date().toISOString(), directory: app.directory, checks };
const check = (condition, label) => {
  assert.ok(condition, label);
  checks.push(label);
  console.log('PASS', label);
};
const expect = (response, status = 200) => {
  assert.equal(response.status, status, response.text?.slice(0, 1500));
  return response.body;
};
const json = (body) => ({
  method: 'POST',
  headers: { 'content-type': 'application/json' },
  body: JSON.stringify(body),
});
const raw = (body) => ({ method: 'POST', headers: { 'content-type': 'text/plain' }, body });
const internal = (path) =>
  request(app.execution.port, path, { headers: { authorization: 'Bearer ' + app.key } });
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
async function until(action, seconds = 45) {
  const deadline = Date.now() + seconds * 1000;
  while (Date.now() < deadline) {
    const value = await action();
    if (value) return value;
    await sleep(100);
  }
  throw new Error('Condition timed out');
}
const source = `using System;
// Original user source must survive validation, saving and reset.
public class Player {
  public void Initialize(int n,int c,int r) {}
  public string GetName() { return "policy warning"; }
  public int MoveNext(int[] map,int p,int[] items) {
    Debug.Print("inspect this output");
    throw new IndexOutOfRangeException();
  }
}`;
const healthy = `public class Player { Helper state=new Helper(); public void Initialize(int n,int c,int r){} public string GetName(){return "policy healthy";} public int MoveNext(int[] map,int p,int[] items){state.Value++;if(state.Value==2)while(true){}return -1;} } class Helper { public int Value{get;set;} }`;
const admin = app.client(),
  other = app.client();
let browser;
const active = [];
try {
  expect(await admin('/api/auth/mock', json({ email: 'admin@company.test' })));
  expect(await other('/api/auth/mock', json({ email: 'tester@company.test' })));
  const capability = expect(await admin('/api/languages')).languages.find((l) => l.id === 'csharp');
  check(
    capability.enabled &&
      capability.resetSupported &&
      capability.profile === 'csharp-policy-reset-v1',
    'matching operation/execution capabilities expose reset policy',
  );
  const contract = expect(await admin('/api/algorithm-assistant/contract?language=csharp'));
  check(
    contract.limits.profile === capability.profile &&
      contract.promptContext.fullRules.includes('try/catch') &&
      contract.promptContext.fullRules.includes('재초기화'),
    'prompt and manual authoring receive the active supported feature/reset rules',
  );
  const warning = expect(await admin('/api/algorithms/validate?language=csharp', raw(source)));
  check(
    warning.executionAllowed &&
      warning.hasWarnings &&
      warning.report.status === 'warning' &&
      warning.report.sampleFailures[0].runtime.errorType === 'IndexOutOfRangeException',
    'real API keeps actionable exception diagnostics while admitting warning code',
  );
  const saved = expect(
    await admin('/api/algorithms?language=csharp&name=policy-warning', raw(source)),
    201,
  );
  const metadata = await until(async () => {
    const value = expect(await admin(`/api/algorithms/${saved.id}?metadata=1`));
    return value.validation?.state === 'pending' ? null : value;
  });
  check(
    metadata.validation.state === 'warning' && metadata.validation.executionAllowed,
    'saved code retains warning execution permission separately from source persistence',
  );
  const download = await admin(`/api/algorithms/${saved.id}/source`);
  expect(download);
  check(
    download.text === source && download.headers['x-coinhunter-metadata'].length < 8192,
    'download preserves exact original source and keeps diagnostics out of headers',
  );
  expect(await other(`/api/algorithms/${saved.id}?metadata=1`), 404);
  check(true, 'another account cannot read source or warning metadata');
  const maps = expect(await admin('/api/maps')).maps;
  const options = {
    mapId: maps[0].id,
    mode: 'practice',
    dummyCount: 0,
    characterId: 'pengko',
    startSlot: 0,
    blackMatter: false,
    destroyWalls: false,
  };
  const failed = expect(
    await admin('/api/matches', json({ ...options, algorithmId: saved.id })),
    201,
  ).id;
  const result = await until(async () => {
    const s = expect(await admin(`/api/matches/${failed}`));
    return s.game.status === 'finished' ? s : null;
  });
  check(
    result.game.reason === 'all-players-disabled',
    'warning-admitted algorithm performs bounded resets and ends when every player is disabled',
  );
  const history = expect(await admin('/api/history')).history;
  check(
    history.some((h) => h.id === failed && h.language === 'csharp'),
    'finished C# history is visible immediately without manual refresh',
  );
  const journal = await admin(`/api/matches/${failed}/recording`);
  expect(journal);
  const events = journal.text.trim().split('\n').map(JSON.parse);
  check(
    events.filter((e) => e.type === 'algorithm-result').length === 2 &&
      events.filter((e) => e.type === 'runner-lifecycle' && e.payload.state === 'ready').length ===
        1,
    'real log has one penalty per failed call and exactly one approved replacement',
  );

  browser = await chromium.launch({
    executablePath:
      process.env.COINHUNTER_BROWSER ||
      'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
    headless: true,
  });
  const page = await browser.newPage({ viewport: { width: 1440, height: 1000 } });
  const errors = [];
  page.on('pageerror', (e) => errors.push(e.message));
  page.on('dialog', (d) => d.accept('버리기'));
  await page.goto(base + '/');
  await page.waitForURL('**/signin**');
  await page.locator('#authenticate:enabled').waitFor();
  await page.selectOption('#identity', 'admin@company.test');
  await page.click('#authenticate');
  await page.waitForURL(base + '/');
  await page.goto(base + '/editor');
  await page.locator('#workbench').waitFor({ state: 'visible' });
  await page.click('#new');
  await page.selectOption('#new-language', 'csharp');
  await page.fill('#new-name', 'C# 정책 검사');
  await page.click('#confirm-new');
  await page.locator('.cm-content[aria-label="C# 알고리즘 코드"]').waitFor();
  await page.check('input[name=strategy-template][value=valuableCoin]');
  await page.locator('#generate-prompt:enabled').waitFor();
  await page.click('#generate-prompt');
  check(
    (await page.locator('#prompt-preview-text').inputValue()).includes('자동/계산 속성'),
    'browser prompt uses selected policy rather than legacy restrictions',
  );
  await page.locator('.cm-content').fill(source);
  await page.click('#validate');
  await page.locator('#validation-status[data-state="warning"]').waitFor({ timeout: 60000 });
  check(
    (await page.locator('#validation-report').inputValue()).includes('IndexOutOfRangeException'),
    'browser warning explains the actual failure without blocking test play',
  );
  await page.click('#testing-view');
  const frame = page.frameLocator('#game');
  await frame.locator('#start-button:enabled').waitFor({ timeout: 60000 });
  const started = page.waitForResponse(
    (r) => r.url().endsWith('/api/matches/prepare') && r.request().method() === 'POST',
    { timeout: 60000 },
  );
  await frame.locator('#start-button').click();
  expect({ status: (await started).status(), text: await (await started).text() }, 201);
  await frame
    .locator('#test-execution-state')
    .filter({ hasText: '실행 중단' })
    .waitFor({ timeout: 60000 });
  check(
    await frame.locator('#test-score').isVisible(),
    'test iframe displays execution disposition and score',
  );
  await page.click('#back-to-editor');
  for (const width of [1440, 768, 390]) {
    await page.setViewportSize({ width, height: 1000 });
    check(
      await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1),
      `warning editor has no horizontal overflow at ${width}px`,
    );
  }
  await page.screenshot({ path: 'artifacts/csharp-policy-warning-editor.png', fullPage: true });
  check(errors.length === 0, 'real browser has no uncaught errors');
  await browser.close();
  browser = null;

  const custom = expect(
    await admin(
      '/api/admin/maps',
      json({
        ...maps[0],
        name: 'Policy acceptance soak',
        settings: {
          ...maps[0].settings,
          actionMs: 100,
          runningTimeMs: 600000,
          itemFirstMs: 600000,
        },
      }),
    ),
    201,
  );
  expect(
    await admin(
      `/api/admin/maps/${custom.map.id}/publish`,
      json({ expected: custom.state, revision: custom.map.revision }),
    ),
  );
  options.mapId = custom.map.id;
  const opponents = new Map();
  for (const client of [admin, other]) {
    const seed = expect(
      await client(
        '/api/matches',
        json({
          ...options,
          source:
            "module.exports=class{initialize(){}getName(){return 'idle history'}moveNext(){return -1}}",
          language: 'javascript',
        }),
      ),
      201,
    ).id;
    await until(async () => expect(await client(`/api/matches/${seed}`)).game.players[0].turn >= 3);
    expect(await client(`/api/matches/${seed}`, { method: 'DELETE' }));
    check(
      expect(await client('/api/history')).history.some((h) => h.id === seed),
      'idle JS algorithm becomes a private historical opponent',
    );
    opponents.set(client, seed);
  }
  const create = async (client) =>
    expect(
      await client(
        '/api/matches',
        json({
          ...options,
          mode: 'duel',
          opponentHistoryId: opponents.get(client),
          language: 'csharp',
          source: healthy,
        }),
      ),
      201,
    ).id;
  active.push([admin, await create(admin)], [other, await create(other)]);
  const startedAt = Date.now();
  const soakMs = Number(process.env.COINHUNTER_POLICY_SOAK_MS || 120000);
  assert.ok(soakMs >= 10000 && soakMs <= 1800000);
  let samples = 0;
  while (Date.now() - startedAt < soakMs) {
    for (const [client, id] of active) {
      const snapshot = expect(await client(`/api/matches/${id}`));
      assert.notEqual(snapshot.game.status, 'finished');
    }
    samples++;
    await sleep(1000);
  }
  proof.soak = { elapsedMs: Date.now() - startedAt, games: 2, samples };
  for (const [client, id] of active) {
    expect(await client(`/api/matches/${id}`, { method: 'DELETE' }));
    const log = await client(`/api/matches/${id}/recording`);
    expect(log);
    const records = log.text.trim().split('\n').map(JSON.parse);
    check(
      records.filter((e) => e.type === 'algorithm-result' && e.payload.player === 0).length > 10,
      'concurrent policy game makes sustained progress and finalizes its full journal',
    );
    const calls = records
      .filter((e) => e.type === 'algorithm-result' && e.payload.player === 0)
      .map((e) => e.payload.result);
    const percentile = (values, p) =>
      values.sort((a, b) => a - b)[Math.min(values.length - 1, Math.floor(values.length * p))];
    proof.soak.results ||= [];
    proof.soak.results.push({
      calls: calls.length,
      timeouts: calls.filter((c) => c.status === 'timeout').length,
      instances: new Set(calls.map((c) => c.instanceId)).size,
      executionP50Ms: percentile(
        calls.map((c) => c.timings.executionMs),
        0.5,
      ),
      executionP95Ms: percentile(
        calls.map((c) => c.timings.executionMs),
        0.95,
      ),
      roundTripP95Ms: percentile(
        calls.map((c) => c.timings.roundTripMs),
        0.95,
      ),
    });
    check(
      calls.some((c) => c.status === 'timeout') &&
        calls.at(-1).status === 'ok' &&
        new Set(calls.map((c) => c.instanceId)).size === 1,
      'public policy reuses the exact instance and member state after a settled timeout',
    );
  }
  active.length = 0;
  const crashed = await create(admin);
  active.push([admin, crashed]);
  await until(async () => expect(await admin(`/api/matches/${crashed}`)).game.players[0].turn > 5);
  const running = expect(await internal(`/internal/v1/matches/${crashed}`));
  process.kill(running.enginePid);
  const final = await until(async () => {
    const v = expect(await internal(`/internal/v1/matches/${crashed}`));
    return v.resultFinalized ? v : null;
  });
  await admin(`/api/matches/${crashed}`);
  const store = JSON.parse(
    await readFile(join(app.directory, 'operations/accounts/store.json'), 'utf8'),
  );
  const stored = store.matches.find((m) => m.id === crashed);
  check(
    stored.completed &&
      stored.recording.durableThroughSeq === final.result.recording.durableThroughSeq &&
      stored.recording.durableThroughSeq > 0,
    'R1 actual engine crash applies only finalized recovered log sequence',
  );
  active.length = 0;
  proof.crash = { recording: stored.recording };
  await app.stopHost(app.operations);
  dotnetEnvironment.Backend__Languages__CSharpPolicyEnabled = 'false';
  app.operations = await app.launch('CoinHunter.Operations.Api', app.operations.port);
  const mismatch = expect(await admin('/api/languages')).languages.find((l) => l.id === 'csharp');
  check(!mismatch.enabled, 'operation/execution profile mismatch closes C# capability');
  expect(await admin('/api/auth/mock', json({ email: 'admin@company.test' })));
  const stale = expect(await admin(`/api/algorithms/${saved.id}?metadata=1`));
  check(
    stale.validation.state === 'stale' && !stale.validation.executionAllowed,
    'policy-version change invalidates stored execution admission without changing source',
  );
  expect(await admin('/api/matches', json({ ...options, algorithmId: saved.id })), 503);
  check(true, 'profile mismatch also blocks backend admission independently of browser capability');
  await app.stopHost(app.operations);
  dotnetEnvironment.Backend__Languages__CSharpPolicyEnabled = 'true';
  app.operations = await app.launch('CoinHunter.Operations.Api', app.operations.port);
  expect(await admin('/api/auth/mock', json({ email: 'admin@company.test' })));
  check(
    expect(await admin('/api/languages')).languages.find((l) => l.id === 'csharp').enabled,
    'matching policy capability recovers after restart',
  );
  check(
    (await admin(`/api/algorithms/${saved.id}/source`)).text === source,
    'restart and policy transition keep original editable bytes',
  );
  const resource = expect(await internal('/internal/v1/resources'));
  proof.resources = resource;
  check(
    resource.reservedMemoryBytes === 0 && resource.reservedProcesses === 0,
    'all acceptance games and host generations release global reservations',
  );
  proof.passed = true;
} finally {
  for (const [client, id] of active)
    await client(`/api/matches/${id}`, { method: 'DELETE' }).catch(() => {});
  await browser?.close();
  await writeFile('artifacts/csharp-policy-smoke.json', JSON.stringify(proof, null, 2));
  await app.close({ keep: true });
}
