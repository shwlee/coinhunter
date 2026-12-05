import test from 'node:test';
import assert from 'node:assert/strict';
import {
  loadAlgorithmContract,
  promptContentVersion,
} from '../backend/node/src/algorithm-assistant/contract.js';
import { buildCopyablePrompt, validatePromptContract } from '../frontend/public/prompt-builder.js';

const strategy = {
  intent: 'generate',
  prompt: '',
  priorities: ['avoidJump', 'double', 'valuableCoin'],
};

test('reset-policy prompts preserve active features, input rules, limits and recovery guidance in both conversation modes', async () => {
  const legacy = await loadAlgorithmContract('csharp');
  const policy = await loadAlgorithmContract('csharp', 'csharp-policy-reset-v1');
  validatePromptContract(policy, 'csharp');
  assert.notEqual(policy.contentVersion, legacy.contentVersion);
  assert.equal(policy.limits.profile, 'csharp-policy-reset-v1');
  assert.equal(policy.limits.callAllocationBytes, 32 * 1024 * 1024);
  for (const mode of ['new', 'continue']) {
    const text = buildCopyablePrompt(policy, strategy, undefined, { conversationMode: mode }).text;
    for (const expected of [
      'int[] map',
      '0=왼쪽',
      '신발/망치/x2/랜덤점프',
      '500ms',
      '32MiB',
      '재초기화',
      '파일·네트워크',
      '__ch_',
    ])
      assert.ok(text.includes(expected), `${mode}: ${expected}`);
    assert.equal(text.includes('static·try/catch/finally·재귀·goto'), false);
  }
  for (const feature of [
    '자동/계산 속성',
    '보조 클래스',
    '동기 Func/Action',
    'try/catch/filter/finally',
  ])
    assert.ok(policy.promptContext.fullRules.includes(feature));
  await assert.rejects(loadAlgorithmContract('csharp', 'arbitrary-profile'), /프로필/);
});

test('each implemented language has its own full/continuation rules, output and content identity', async () => {
  const js = await loadAlgorithmContract(),
    cs = await loadAlgorithmContract('csharp');
  assert.notEqual(cs.contentVersion, js.contentVersion);
  assert.deepEqual(cs.strategies, js.strategies);
  assert.deepEqual(cs.priorityWeights, js.priorityWeights);
  validatePromptContract(cs, 'csharp');
  assert.throws(() => validatePromptContract(js, 'csharp'), /규약/);
  await assert.rejects(loadAlgorithmContract('python'), /지원하지 않는/);
  for (const contract of [js, cs]) {
    assert.equal(contract.contentVersion, promptContentVersion(contract));
    assert.equal(
      contract.contentVersion,
      (await loadAlgorithmContract(contract.language)).contentVersion,
    );
    const full = buildCopyablePrompt(contract, strategy);
    const short = buildCopyablePrompt(contract, strategy, undefined, {
      conversationMode: 'continue',
    });
    assert.equal(full.language, contract.language);
    assert.ok(full.text.includes(contract.promptContext.fullRules));
    assert.ok(full.text.includes('```' + contract.language));
    assert.ok(short.length < full.length);
    assert.ok(short.text.includes(contract.promptContext.continuationRules));
    assert.equal(short.text.includes(contract.promptContext.fullRules), false);
    assert.ok(full.text.endsWith(contract.outputInstructions.prompt));
  }
});

test('C# prompts carry concrete signatures, game values, allowed APIs and enforced limits without JS bindings', async () => {
  const cs = await loadAlgorithmContract('csharp');
  const text = buildCopyablePrompt(cs, strategy).text;
  for (const expected of [
    'C# 알고리즘 작성 요청',
    'public class Player',
    'void Initialize(int myNumber, int column, int row)',
    'string GetName()',
    'int MoveNext(int[] map, int myPosition, int[] items)',
    '0 왼쪽, 1 위, 2 오른쪽, 3 아래',
    '신발·망치·x2·랜덤점프',
    '500ms',
    '32MiB',
    '1048576',
    '65536',
    'Queue<T>',
    'PriorityQueue<T,int>',
    'try/catch/finally',
    'Task',
    '재귀',
    'goto',
    'Debug.Print',
    '__ch_',
    'CoinHunter',
    'Array.Fill',
    'TryGetValue',
    '금지',
  ])
    assert.ok(text.includes(expected), expected);
  assert.equal(/\{\{[A-Z_]+\}\}/.test(text), false);
  assert.equal(text.includes('QuickJS guest heap'), false);
  assert.equal(text.includes('```javascript'), false);
  assert.equal(text.includes('module.exports = class Player'), false);
  assert.equal(text.includes('debug.print('), false);
  assert.ok(!cs.promptContext.starterSource.includes('static'));
  for (const rules of [cs.promptContext.fullRules, cs.promptContext.continuationRules]) {
    assert.ok(rules.includes('__ch_'));
    assert.ok(rules.includes('System·CoinHunter·Debug'));
  }
  assert.equal(cs.limits.callAllocationBytes, 32 * 1024 * 1024);
  assert.equal(cs.limits.profile, 'csharp-restricted-c1-v5');
  assert.equal(cs.limits.dataShapes.tupleMaxElements, 7);
  assert.equal(cs.limits.dataShapes.structMaxFields, 32);
  assert.equal(cs.limits.dataShapes.arrayMaxRank, 4);
  assert.equal(cs.limits.dataShapes.arrayMaxDepth, 8);
  for (const rules of [cs.promptContext.fullRules, cs.promptContext.continuationRules])
    for (const feature of ['tuple', 'struct', '다차원', '가변'])
      assert.ok(rules.includes(feature), feature);
  const changed = structuredClone(cs);
  changed.limits.callAllocationBytes++;
  assert.notEqual(promptContentVersion(changed), cs.contentVersion);
});

test('C# modification preserves exact source and continuation context without leaking previous JavaScript rules', async () => {
  const cs = await loadAlgorithmContract('csharp');
  const source = cs.promptContext.starterSource + '\n// 한글 😀 ``` [출력 형식]\n';
  for (const conversationMode of ['new', 'continue']) {
    const result = buildCopyablePrompt(cs, { ...strategy, intent: 'modify' }, source, {
      conversationMode,
    });
    assert.ok(result.text.includes(JSON.stringify(source)));
    assert.equal(result.includesSource, true);
    assert.equal(result.includesExample, false);
    assert.equal(result.language, 'csharp');
  }
});
