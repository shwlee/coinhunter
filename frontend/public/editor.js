import { api, accountBar, loadAccountList, writeAlgorithm } from './account.js';
import { createCodeEditor } from '/code-editor.js';
import { PRIORITY_WEIGHTS, STRATEGY_TEMPLATES } from './shared/strategy-templates.js';
import { initializePromptAssistant } from './prompt-assistant.js';
import {
  createNewAlgorithmDialog,
  createAlgorithm,
  readAlgorithmName,
} from './new-algorithm-dialog.js';
import {
  ALGORITHM_LANGUAGES,
  DEFAULT_CAPABILITIES,
  algorithmLanguage,
  languageFromFilename,
  unavailableLanguage,
  emptyAlgorithmFor,
  diagnosticPosition,
} from './algorithm-languages.js';
const $ = (id) => document.getElementById(id);
const editor = createCodeEditor($('code'), $('code-editor'), $('cursor'));
let documentLanguage = 'javascript';
let languageCapabilities = DEFAULT_CAPABILITIES;
let authenticated = false;
let testLanguage = null;
let documentId = null,
  revision = null,
  documentName = '새 알고리즘',
  documentOrigin = '새 문서 · 아직 저장하지 않음',
  saved = null,
  saving = false,
  testing = false,
  testReady = false,
  pendingTest = null,
  preparedRequest = null,
  testSource = null,
  testRequestId = 0;
let validationRequestId = 0;
let savedValidationRequestId = 0;
let documentLoadVersion = 0;
let applyingLoadVersion = null;
let leavingWorkbench = false;
let promptAssistant = null;
const templateControls = new Map();
const priorityIds = [];
function refreshTemplates() {
  const count = priorityIds.length;
  $('template-count').textContent = `${count} / 3`;
  for (const [id, { option, checkbox, rank }] of templateControls) {
    const position = priorityIds.indexOf(id);
    const unavailable = count === 3 && !checkbox.checked;
    checkbox.disabled = unavailable;
    option.classList.toggle('selected', checkbox.checked);
    option.classList.toggle('unavailable', unavailable);
    rank.hidden = position < 0;
    rank.textContent = position < 0 ? '' : `${position + 1}순위`;
  }
  const list = $('template-priorities');
  list.replaceChildren();
  list.hidden = count === 0;
  priorityIds.forEach((id, index) => {
    const template = STRATEGY_TEMPLATES.find((item) => item.id === id);
    const label = template.label;
    const row = document.createElement('li');
    row.draggable = true;
    row.dataset.templateId = id;
    row.title = `${template.description} 드래그하여 순서를 바꿀 수 있습니다.`;
    row.setAttribute('aria-label', `${index + 1}순위 ${label}, 드래그 또는 버튼으로 순서 변경`);
    row.addEventListener('dragstart', (event) => {
      event.dataTransfer.effectAllowed = 'move';
      event.dataTransfer.setData('text/plain', id);
      row.classList.add('dragging');
    });
    row.addEventListener('dragend', () => {
      row.classList.remove('dragging');
      for (const item of list.children) item.classList.remove('drag-over');
    });
    row.addEventListener('dragover', (event) => {
      if (!event.dataTransfer.types.includes('text/plain')) return;
      event.preventDefault();
      event.dataTransfer.dropEffect = 'move';
      row.classList.add('drag-over');
    });
    row.addEventListener('dragleave', () => row.classList.remove('drag-over'));
    row.addEventListener('drop', (event) => {
      event.preventDefault();
      const sourceId = event.dataTransfer.getData('text/plain');
      const from = priorityIds.indexOf(sourceId);
      const to = priorityIds.indexOf(id);
      if (from < 0 || to < 0 || from === to) return;
      priorityIds.splice(from, 1);
      priorityIds.splice(to, 0, sourceId);
      refreshTemplates();
    });
    const text = document.createElement('span');
    text.textContent = `${index + 1}순위 · ${label}`;
    const weight = document.createElement('small');
    weight.textContent = `자동 가중치 ${PRIORITY_WEIGHTS[index]}`;
    const controls = document.createElement('span');
    controls.className = 'priority-controls';
    for (const [direction, arrow, action] of [
      [-1, '↑', '올리기'],
      [1, '↓', '내리기'],
    ]) {
      const button = document.createElement('button');
      button.type = 'button';
      button.textContent = arrow;
      button.setAttribute('aria-label', `${label} 우선순위 ${action}`);
      button.disabled = index + direction < 0 || index + direction >= count;
      button.onclick = () => {
        const next = index + direction;
        [priorityIds[index], priorityIds[next]] = [priorityIds[next], priorityIds[index]];
        refreshTemplates();
        const moved = list.children[next].querySelectorAll('button');
        (moved[direction < 0 && next === 0 ? 1 : 0] || moved[0]).focus();
      };
      controls.append(button);
    }
    row.append(text, weight, controls);
    list.append(row);
  });
  document.dispatchEvent(new Event('ai-priorities-changed'));
}
function clearTemplates() {
  priorityIds.length = 0;
  for (const { checkbox } of templateControls.values()) checkbox.checked = false;
  refreshTemplates();
}
for (const template of STRATEGY_TEMPLATES) {
  const option = document.createElement('div');
  option.className = 'template-option';
  const pick = document.createElement('label');
  pick.className = 'template-pick';
  const checkbox = document.createElement('input');
  checkbox.type = 'checkbox';
  checkbox.value = template.id;
  checkbox.name = 'strategy-template';
  const name = document.createElement('strong');
  name.textContent = template.label;
  pick.title = template.description;
  pick.append(checkbox, name);
  const rank = document.createElement('span');
  rank.className = 'template-rank';
  option.append(pick, rank);
  $('template-options').append(option);
  templateControls.set(template.id, { option, checkbox, rank });
  checkbox.addEventListener('change', () => {
    if (checkbox.checked) priorityIds.push(template.id);
    else priorityIds.splice(priorityIds.indexOf(template.id), 1);
    refreshTemplates();
  });
}
refreshTemplates();
function clearValidationDetails() {
  $('validation-details').hidden = true;
  $('validation-details').open = false;
  $('validation-report').value = '';
}
function validationStatus(state, message) {
  clearValidationDetails();
  $('validation-status').hidden = false;
  $('validation-status').dataset.state = state;
  $('validation-status').textContent = message;
}
function validationWarnings(result) {
  const inspection = result.inspection;
  const warnings = inspection?.diagnostics?.filter((d) => d.severity === 'warning') || [];
  if (!warnings.length) return false;
  const lines = [
    '경고가 있지만 실행할 수 있습니다. 실패한 턴은 패널티이며 복구 불가 실패는 인스턴스를 재초기화합니다.',
    '',
  ];
  for (const warning of warnings)
    lines.push(
      `${warning.code}${warning.line ? ` · ${warning.line}줄 ${warning.column}열` : ''}: ${warning.message}`,
    );
  if (inspection.omittedDiagnostics)
    lines.push(`진단 ${inspection.omittedDiagnostics}개가 생략되었습니다.`);
  const report = result.report || result;
  for (const failure of report.sampleFailures || []) {
    const runtime = failure.runtime;
    lines.push(
      '',
      `샘플 ${failure.scenario} · P${failure.player + 1} · ${failure.phase} · ${failure.status}`,
      `호출 ${failure.callId ?? '-'} · ${failure.elapsedMs?.toFixed(1) ?? '-'}ms`,
    );
    if (runtime?.errorType) lines.push(`예외 종류: ${runtime.errorType}`);
    if (runtime?.message) lines.push(runtime.message);
    if (runtime?.lastGuardLine)
      lines.push(
        `마지막 검사 위치: ${runtime.lastGuardLine}줄 ${runtime.lastGuardColumn}열 (정확한 예외 위치가 아닐 수 있음)`,
      );
    for (const log of runtime?.logs || []) lines.push(`[출력] ${log}`);
  }
  const omitted = (report.sampleFailureCount || 0) - (report.sampleFailures?.length || 0);
  if (omitted > 0) lines.push(`샘플 실패 상세 ${omitted}개 생략`);
  $('validation-report').value = lines.join('\n');
  $('validation-details').hidden = false;
  $('validation-details').open = true;
  return true;
}
function validationDetails(error) {
  const diagnostic = error.diagnostic;
  const position = diagnosticPosition(diagnostic, $('code').value);
  const detail = typeof diagnostic?.detail === 'object' ? diagnostic.detail : null;
  const runtime = detail?.runtime;
  const stageLabel =
    diagnostic?.stageLabel ||
    {
      compile: '컴파일·작성 규약',
      environment: '검사 환경',
      construct: '플레이어 생성',
      initialize: '초기화',
      getName: '이름 조회',
      moveNext: '이동 알고리즘',
    }[diagnostic?.stage] ||
    '검사 요청';
  const lines = [
    `검사 단계: ${stageLabel}`,
    `오류: ${runtime?.message || detail?.message || (typeof diagnostic?.detail === 'string' ? diagnostic.detail : error.message)}`,
  ];
  for (const entry of diagnostic?.details || [])
    lines.push(
      `${entry.code || ''} · ${entry.line || '?'}줄 ${entry.column || '?'}열 · ${entry.message}`,
    );
  if (diagnostic?.omittedDiagnostics)
    lines.push(
      `진단 ${diagnostic.totalDiagnostics}개 중 ${diagnostic.details.length}개 표시 · ${diagnostic.omittedDiagnostics}개 생략. 표시된 오류를 수정한 후 다시 검사하세요.`,
    );
  if (diagnostic?.truncatedMessages)
    lines.push(`긴 진단 메시지 ${diagnostic.truncatedMessages}개를 축약했습니다.`);
  if (runtime?.errorType) lines.push(`예외 종류: ${runtime.errorType}`);
  if (detail?.code) lines.push(`진단 코드: ${detail.code}`);
  if (detail?.phase) lines.push(`실행 단계: ${detail.phase} · 판정: ${detail.status}`);
  if (detail?.scenario)
    lines.push(
      `검사 조건: ${detail.scenario} · 플레이어 ${detail.player} · ${detail.turn || '?'}회 이동`,
    );
  if (Number.isFinite(detail?.elapsedMs))
    lines.push(`실행 시간: ${detail.elapsedMs.toFixed(2)}ms / 제한 ${detail.limitMs}ms`);
  if (diagnostic?.hint) lines.push('', `수정 안내: ${diagnostic.hint}`);
  if (position) lines.push('', `위치: ${position.line}줄 ${position.column}열`);
  if (runtime?.lastGuardLine && runtime?.lastGuardColumn)
    lines.push(`마지막 실행 확인: ${runtime.lastGuardLine}줄 ${runtime.lastGuardColumn}열`);
  if (runtime?.reuseAllowed === false) lines.push('실행기 상태: 재사용 불가');
  if (diagnostic?.context) {
    const { columns, rows, player, call } = diagnostic.context;
    lines.push(
      '',
      `검사 조건: ${columns}×${rows} 맵 · 플레이어 ${player}${call ? ` · ${call}회 호출` : ''}`,
    );
  }
  const logs = runtime?.logs || diagnostic?.logs;
  if (logs?.length)
    lines.push(
      '',
      `실패한 호출의 ${documentLanguage === 'csharp' ? 'Debug.Print' : 'debug.print'} 출력:`,
      ...logs,
    );
  const droppedLogs = runtime?.droppedLogs ?? diagnostic?.droppedLogs;
  if (droppedLogs) lines.push(`출력 한도로 ${droppedLogs}개 메시지를 생략했습니다.`);
  if (runtime?.truncatedLogs)
    lines.push(`긴 출력 메시지 ${runtime.truncatedLogs}개를 축약했습니다.`);
  $('validation-report').value = lines.join('\n');
  $('validation-details').hidden = false;
  $('validation-details').open = true;
}
function setValidationBusy(busy) {
  const button = $('validate');
  const label = busy ? '코드 검사 중…' : '코드 검사';
  button.disabled = busy;
  button.setAttribute('aria-label', label);
  button.setAttribute('aria-busy', String(busy));
  button.dataset.tooltip = label;
}
const contents = () => ({
  name: documentName,
  language: documentLanguage,
  source: $('code').value,
});
const hasChanged = (snapshot) =>
  !snapshot ||
  snapshot.name !== documentName ||
  snapshot.language !== documentLanguage ||
  snapshot.source !== $('code').value;
const dirty = () => hasChanged(saved);
function hasUnsavedChanges() {
  const input = $('rename-name');
  const name = input.value.trim();
  return saved && (dirty() || (!input.hidden && name && name !== documentName));
}
const notice = (text) => {
  $('notice').textContent = text;
};
const refreshState = () => {
  $('document-name-changed').hidden = !saved || saved.name === documentName;
  $('save-state').textContent = !documentId ? '미저장' : dirty() ? '미저장 변경 있음' : '저장됨';
  refreshTestCodeState();
};
function setDocumentOrigin(kind, detail = '') {
  documentOrigin =
    kind === 'library'
      ? `내 저장 코드에서 불러옴 · ${detail}`
      : kind === 'file'
        ? `내 PC 파일에서 가져옴 · ${detail}`
        : kind === 'saved'
          ? `내 계정에 저장됨 · ${detail}`
          : '새 문서 · 아직 저장하지 않음';
  $('document-origin').textContent = documentOrigin;
}
function updateDocumentUrl() {
  const url = new URL(location.href);
  if (documentId) url.searchParams.set('algorithmId', documentId);
  else url.searchParams.delete('algorithmId');
  if (url.href !== location.href) history.replaceState(history.state, '', url);
}
function refreshTestCodeState() {
  const changed =
    testSource !== null && ($('code').value !== testSource || documentLanguage !== testLanguage);
  $('test-code-state').hidden = !changed;
  $('test-code-state').textContent = testing
    ? '현재 편집 코드가 실행 중인 코드와 다릅니다. 변경 사항은 다음 테스트에 적용됩니다.'
    : '현재 편집 코드가 테스트에 전달한 코드와 다릅니다. 편집기에서 플레이 버튼을 눌러 다시 테스트하세요.';
}
const run = (operation) => async () => {
  try {
    await operation();
  } catch (error) {
    notice(error.message);
  }
};
function refreshLanguageUi() {
  const language = algorithmLanguage(documentLanguage);
  $('algorithm-language').textContent = language.name;
  const reason = unavailableLanguage(languageCapabilities, documentLanguage, authenticated);
  $('language-status').hidden = !reason && documentLanguage !== 'csharp';
  $('language-status').textContent =
    reason ||
    '사용 제한과 실행 한도를 작성 규약에서 확인하세요. 제한 위반은 승인 검사 실패 또는 게임 실행 오류로 처리됩니다.';
  $('code-language-label').textContent = `${language.name} · 단일 파일`;
  $('code').setAttribute('aria-label', `${language.name} 알고리즘 코드`);
  $('import').accept = ALGORITHM_LANGUAGES.filter(
    (item) => !unavailableLanguage(languageCapabilities, item.id, authenticated),
  )
    .map((item) => item.extension)
    .join(',');
  $('import').setAttribute('aria-label', '내 PC에서 알고리즘 파일 가져오기');
  $('language-example').href = `/api/example?language=${documentLanguage}`;
  $('language-example').download = `nearest-coin${language.extension}`;
  $('language-example').hidden = Boolean(reason);
  $('language-rules-button').hidden = documentLanguage !== 'csharp';
  $('language-rules').hidden = true;
  queueEditorRefresh();
}
function renderCSharpGuidance(contract, language, status) {
  if (language !== 'csharp' || documentLanguage !== 'csharp') return;
  const guide = contract?.usageGuidance;
  const rulesStatus = $('csharp-rules-status');
  rulesStatus.hidden = status === 'ready';
  rulesStatus.textContent =
    status === 'ready'
      ? ''
      : status === 'failed'
        ? '작성 규약을 불러오지 못했습니다. 작성 도우미에서 규약을 새로고침하세요.'
        : '작성 규약을 불러오고 있습니다…';
  $('csharp-restrictions-notice').textContent =
    guide?.notice ||
    '아래의 금지 기능을 사용하면 코드 검사를 통과할 수 없습니다. 검사 결과에서 오류 이유와 확인할 코드 위치를 볼 수 있습니다.';
  for (const [id, entries] of [['csharp-restrictions', guide?.restrictions]]) {
    $(id).replaceChildren(
      ...(entries || []).map((text) => {
        const item = document.createElement('li');
        item.textContent = text;
        return item;
      }),
    );
  }
  $('csharp-full-rules').textContent = contract?.promptContext.fullRules || '';
  $('language-rules').dataset.profile = contract?.limits.profile || '';
}
$('language-rules-button').onclick = () => {
  $('language-rules').hidden = !$('language-rules').hidden;
  $('language-rules').open = !$('language-rules').hidden;
};
function showPanel(panel) {
  if (panel !== 'writing') setCodeMaximized(false);
  document.body.dataset.panel = panel;
  if (panel === 'writing') editor.refresh();
}
const returnToEditor = () => showPanel('writing');
$('back-to-editor').onclick = returnToEditor;
function loadError(message) {
  $('load-error').textContent = message;
  $('load-error').hidden = false;
}
function updateLoadAction() {
  $('open').disabled =
    applyingLoadVersion === documentLoadVersion ||
    (!$('library').value && !$('import').files.length);
}
function loadSelectionChanged() {
  documentLoadVersion++;
  $('load-error').hidden = true;
  updateLoadAction();
}
$('load-mode').onclick = async () => {
  const dialog = $('load-panel');
  if (!dialog.open) $('import').value = '';
  loadSelectionChanged();
  dialog.showModal();
  try {
    await library();
  } catch (error) {
    if (dialog.open) loadError(error.message);
  }
};
$('cancel-load').onclick = () => $('load-panel').close();
$('load-panel').addEventListener('close', () => {
  if ($('load-panel').open) return;
  documentLoadVersion++;
  $('import').value = '';
  updateLoadAction();
});
$('library').onchange = () => {
  if ($('library').value) $('import').value = '';
  loadSelectionChanged();
};
$('import').onchange = () => {
  if ($('import').files.length) $('library').value = '';
  loadSelectionChanged();
};
const aiLayout = document.querySelector('.editing-layout');
const aiGripper = $('resize-ai');
const aiWidthStorageKey = 'coinhunter.aiSidebarWidth';
let preferredAiWidth = 376;
try {
  const stored = Number(localStorage.getItem(aiWidthStorageKey));
  if (stored >= 300 && stored <= 720) preferredAiWidth = stored;
} catch {
  // Resizing still works when storage is unavailable.
}
function aiWidthBounds() {
  const max = Math.max(240, Math.min(720, aiLayout.clientWidth - 12 - 340));
  return { min: Math.min(300, max), max };
}
let editorRefreshQueued = false;
function queueEditorRefresh() {
  if (editorRefreshQueued) return;
  editorRefreshQueued = true;
  requestAnimationFrame(() => {
    editorRefreshQueued = false;
    editor.refresh();
  });
}
function applyAiWidth() {
  if (!aiLayout.clientWidth) return;
  const { min, max } = aiWidthBounds();
  const width = Math.round(Math.max(min, Math.min(max, preferredAiWidth)));
  aiLayout.style.setProperty('--ai-sidebar-width', `${width}px`);
  aiGripper.setAttribute('aria-valuemin', String(Math.round(min)));
  aiGripper.setAttribute('aria-valuemax', String(Math.round(max)));
  aiGripper.setAttribute('aria-valuenow', String(width));
  aiGripper.setAttribute('aria-valuetext', `${width}픽셀`);
  queueEditorRefresh();
}
function rememberAiWidth() {
  preferredAiWidth = Number(aiGripper.getAttribute('aria-valuenow'));
  try {
    localStorage.setItem(aiWidthStorageKey, String(Math.round(preferredAiWidth)));
  } catch {
    // Keep the selected width for this page.
  }
}
let resizePointer = null;
aiGripper.addEventListener('pointerdown', (event) => {
  if (event.button !== 0 || matchMedia('(max-width: 760px)').matches || $('ai-panel').hidden)
    return;
  event.preventDefault();
  resizePointer = {
    id: event.pointerId,
    x: event.clientX,
    width: $('ai-panel').parentElement.getBoundingClientRect().width,
  };
  aiGripper.setPointerCapture(event.pointerId);
  aiLayout.classList.add('resizing');
});
aiGripper.addEventListener('pointermove', (event) => {
  if (resizePointer?.id !== event.pointerId) return;
  preferredAiWidth = resizePointer.width + resizePointer.x - event.clientX;
  applyAiWidth();
});
function finishAiResize(event) {
  if (resizePointer?.id !== event.pointerId) return;
  resizePointer = null;
  aiLayout.classList.remove('resizing');
  rememberAiWidth();
}
aiGripper.addEventListener('pointerup', finishAiResize);
aiGripper.addEventListener('pointercancel', finishAiResize);
aiGripper.addEventListener('keydown', (event) => {
  if (matchMedia('(max-width: 760px)').matches) return;
  const { min, max } = aiWidthBounds();
  const current = Number(aiGripper.getAttribute('aria-valuenow'));
  if (event.key === 'ArrowLeft') preferredAiWidth = current + 20;
  else if (event.key === 'ArrowRight') preferredAiWidth = current - 20;
  else if (event.key === 'Home') preferredAiWidth = min;
  else if (event.key === 'End') preferredAiWidth = max;
  else return;
  event.preventDefault();
  applyAiWidth();
  rememberAiWidth();
});
function setAiOpen(open) {
  $('ai-panel').hidden = !open;
  aiLayout.classList.toggle('ai-open', open);
  $('toggle-ai').setAttribute('aria-expanded', String(open));
  const label = `알고리즘 작성 도우미 ${open ? '접기' : '펼치기'}`;
  $('toggle-ai').setAttribute('aria-label', label);
  $('toggle-ai').dataset.tooltip = label;
  $('ai-arrow').textContent = open ? '›' : '‹';
  if (open) applyAiWidth();
  editor.refresh();
}
$('toggle-ai').onclick = () => setAiOpen($('ai-panel').hidden);
function setCodeMaximized(maximized) {
  document.body.classList.toggle('code-maximized', maximized);
  const button = $('maximize-code');
  const label = maximized ? '코드 영역 원래 크기로' : '코드 영역 최대화';
  button.setAttribute('aria-pressed', String(maximized));
  button.setAttribute('aria-label', label);
  button.dataset.tooltip = label;
  button.querySelector('use').setAttribute('href', maximized ? '#icon-collapse' : '#icon-expand');
  queueEditorRefresh();
}
function setDocumentName(name) {
  documentName = name;
  $('document-title').textContent = name;
  $('edit-document-name').title = `${name} · 알고리즘 이름 편집`;
}
function closeRename() {
  $('rename-name').hidden = true;
  $('rename-error').hidden = true;
  $('edit-document-name').hidden = false;
}
function applyDocumentName() {
  const input = $('rename-name');
  if (input.hidden) return;
  closeRename();
  try {
    setDocumentName(readAlgorithmName(input.value));
    refreshState();
  } catch (error) {
    $('rename-error').textContent = error.message;
    $('rename-error').hidden = false;
  }
}
$('edit-document-name').onclick = () => {
  const input = $('rename-name');
  input.value = documentName;
  $('rename-error').hidden = true;
  $('edit-document-name').hidden = true;
  input.hidden = false;
  input.focus();
  input.select();
};
$('rename-name').onblur = applyDocumentName;
$('rename-name').onkeydown = (event) => {
  if (event.key !== 'Enter' && event.key !== 'Escape') return;
  if (event.isComposing) return;
  event.preventDefault();
  event.stopPropagation();
  if (event.key === 'Enter') applyDocumentName();
  else closeRename();
  $('edit-document-name').focus();
};
$('maximize-code').onclick = () =>
  setCodeMaximized(!document.body.classList.contains('code-maximized'));
document.addEventListener('keydown', (event) => {
  if (event.key !== 'Escape' || !document.body.classList.contains('code-maximized')) return;
  if (document.querySelector('dialog[open]')) return;
  setCodeMaximized(false);
});
function reset(item, origin = item?.id ? 'library' : 'new', detail = item?.name || '') {
  documentLoadVersion++;
  savedValidationRequestId++;
  validationRequestId++;
  documentId = item?.id || null;
  revision = item?.revision || null;
  setDocumentName(item?.name || '새 알고리즘');
  closeRename();
  documentLanguage = item?.language || 'javascript';
  algorithmLanguage(documentLanguage);
  editor.setLanguage(documentLanguage);
  refreshLanguageUi();
  setDocumentOrigin(origin, detail);
  $('code').value = item?.source || '';
  $('code-error').hidden = true;
  $('validation-status').hidden = true;
  clearValidationDetails();
  setValidationBusy(false);
  saved = contents();
  promptAssistant?.reset();
  if (!testing) {
    testSource = null;
    preparedRequest = null;
    pendingTest = null;
  }
  refreshState();
  if (item?.validation) followSavedValidation(item, $('code').value);
}
async function mayDiscard() {
  applyDocumentName();
  if (!dirty()) return true;
  const choice = prompt(
    '미저장 변경이 있습니다. 저장하려면 "저장", 버리려면 "버리기"를 입력하세요. 취소하면 현재 작업을 유지합니다.',
  );
  if (choice === '버리기') return true;
  if (choice === '저장') {
    return (await requestSave()) && !dirty();
  }
  return false;
}
let libraryRequestId = 0;
async function library() {
  const requestId = ++libraryRequestId;
  let algorithms;
  try {
    algorithms = await loadAccountList('/api/algorithms', 'algorithms');
  } catch (error) {
    if (requestId !== libraryRequestId) return;
    throw error;
  }
  if (requestId !== libraryRequestId) return;
  // Preserve the selection made while fetching, rather than the value before the request.
  const selected = $('library').value;
  $('library').replaceChildren(new Option('저장 코드 선택', ''));
  for (const item of algorithms)
    $('library').add(
      new Option(`${item.name} · ${algorithmLanguage(item.language).name}`, item.id),
    );
  $('library').value = algorithms.some((item) => item.id === selected) ? selected : '';
  if (selected && !$('library').value) documentLoadVersion++;
  updateLoadAction();
}
async function refreshLibraryAfterSave(message) {
  try {
    await library();
    notice(message);
  } catch {
    notice('저장했습니다. 목록 갱신은 불러오기 화면에서 다시 시도하세요.');
  }
}
async function save(copy, name) {
  if (saving) return false;
  const source = $('code').value;
  const language = documentLanguage;
  const unavailable = unavailableLanguage(languageCapabilities, language, authenticated);
  if (unavailable) throw new Error(unavailable);
  saving = true;
  $('confirm-save').disabled = $('cancel-save').disabled = true;
  $('save-error').hidden = true;
  $('save-feedback').textContent = '저장하기 전에 코드를 검사하고 있습니다…';
  $('save-feedback').hidden = false;
  try {
    const item = await writeAlgorithm({
      id: copy ? null : documentId,
      revision,
      name,
      language,
      source,
    });
    documentId = item.id;
    revision = item.revision;
    updateDocumentUrl();
    setDocumentName(item.name);
    closeRename();
    setDocumentOrigin('saved', item.name);
    saved = { name: item.name, language, source };
    refreshState();
    followSavedValidation(item, source);
    await refreshLibraryAfterSave('코드 검사 후 저장했습니다.');
    return true;
  } finally {
    saving = false;
    $('confirm-save').disabled = $('cancel-save').disabled = false;
    $('save-feedback').hidden = true;
  }
}
async function followSavedValidation(item, source) {
  const requestId = ++savedValidationRequestId;
  for (let attempt = 0; attempt < (item.language === 'csharp' ? 130 : 45); attempt++) {
    if (
      requestId !== savedValidationRequestId ||
      item.id !== documentId ||
      item.revision !== revision ||
      source !== $('code').value
    )
      return;
    const state = item.validation || { state: 'stale', message: '현재 규약으로 다시 검사하세요.' };
    validationStatus(
      state.state === 'warning'
        ? 'warning'
        : state.state === 'passed'
          ? 'success'
          : state.state === 'failed'
            ? 'error'
            : state.state === 'pending'
              ? 'pending'
              : 'changed',
      state.message,
    );
    if (state.diagnostic)
      validationDetails({ message: state.message, diagnostic: state.diagnostic });
    else if (state.inspection) validationWarnings(state);
    if (state.state !== 'pending') return;
    await new Promise((resolve) => setTimeout(resolve, 1000));
    if (
      requestId !== savedValidationRequestId ||
      item.id !== documentId ||
      source !== $('code').value
    )
      return;
    try {
      item = await api(`/api/algorithms/${item.id}?metadata=1`);
    } catch {
      if (requestId === savedValidationRequestId)
        validationStatus(
          'changed',
          '저장된 코드의 검사 상태를 확인하지 못했습니다. 다시 검사하세요.',
        );
      return;
    }
  }
  validationStatus(
    'changed',
    '검사 상태 조회가 지연됩니다. 코드는 저장돼 있습니다. 다시 검사하세요.',
  );
}
let saveOutcome = false;
function requestSave() {
  const dialog = $('save-dialog');
  if (saving || dialog.open) return Promise.resolve(false);
  saveOutcome = false;
  $('name').value = documentName;
  $('save-source').textContent = `현재 코드의 출처: ${documentOrigin}`;
  if (documentId) $('overwrite-label').textContent = `원본 “${saved.name}”에 덮어쓰기`;
  $('save-error').hidden = true;
  $('save-feedback').hidden = true;
  $('save-options').hidden = !documentId;
  $('overwrite-option').hidden = !documentId;
  dialog.querySelector('input[value="overwrite"]').checked = Boolean(documentId);
  dialog.querySelector('input[value="copy"]').checked = !documentId;
  dialog.showModal();
  $('name').focus();
  $('name').select();
  return new Promise((resolve) => {
    dialog.addEventListener('close', () => resolve(saveOutcome), { once: true });
  });
}
$('save-form').onsubmit = async (event) => {
  event.preventDefault();
  try {
    const name = readAlgorithmName($('name').value);
    const copy = !documentId || $('save-form').elements['save-kind'].value === 'copy';
    if (await save(copy, name)) {
      saveOutcome = true;
      $('save-dialog').close();
    }
  } catch (error) {
    if (error.code === 'algorithm_validation_failed') {
      savedValidationRequestId++;
      validationStatus('error', `저장 실패 · ${error.message}`);
      validationDetails(error);
      const position = diagnosticPosition(error.diagnostic, $('code').value);
      if (position) editor.showError(position.offset);
      $('save-error').textContent = position
        ? `코드를 저장하지 못했습니다. ${position.line}줄 ${position.column}열 · ${error.message}`
        : `코드를 저장하지 못했습니다. ${error.message}`;
    } else $('save-error').textContent = error.message;
    $('save-error').hidden = false;
  }
};
$('cancel-save').onclick = () => $('save-dialog').close();
$('save-dialog').oncancel = (event) => {
  if (saving) event.preventDefault();
};
$('code').oninput = () => {
  $('code-error').hidden = true;
  if (!$('validation-status').hidden)
    validationStatus('changed', '코드가 변경되었습니다. 다시 검사하세요.');
  refreshState();
};
$('code').onkeyup = $('code').onclick = () => {
  $('cursor').textContent =
    `줄 ${$('code').value.slice(0, $('code').selectionStart).split('\n').length} · ${new TextEncoder().encode($('code').value).length} bytes`;
};
$('code').onkeydown = (event) => {
  if (event.key === 'Tab') {
    event.preventDefault();
    document.execCommand('insertText', false, '  ');
  }
};
$('undo').onclick = () => {
  editor.undo();
  refreshState();
};
$('redo').onclick = () => {
  editor.redo();
  refreshState();
};
$('find').onclick = () => {
  const query = $('search').value;
  if (!query) return;
  const text = $('code').value;
  let at = text.indexOf(query, $('code').selectionEnd);
  if (at < 0) at = text.indexOf(query);
  if (at < 0) {
    notice('검색 결과가 없습니다.');
    return;
  }
  $('code').focus();
  $('code').setSelectionRange(at, at + query.length);
};
$('search').onkeydown = (event) => {
  if (event.key !== 'Enter' || event.isComposing) return;
  event.preventDefault();
  $('find').click();
};
$('save').onclick = () => requestSave();
$('workbench-back').onclick = run(async () => {
  if (leavingWorkbench || saving || (authenticated && !(await mayDiscard()))) return;
  leavingWorkbench = true;
  if (window.navigation?.canGoBack ?? history.length > 1) history.back();
  else location.assign('/');
});
const newDialog = $('new-dialog');
const openNewAlgorithm = createNewAlgorithmDialog(newDialog, async (draft) => {
  if (saving || !(await mayDiscard())) return false;
  saving = true;
  try {
    const item = await createAlgorithm(draft);
    clearTemplates();
    $('prompt').value = '';
    $('search').value = '';
    reset(item, 'saved');
    updateDocumentUrl();
    showPanel('writing');
    await refreshLibraryAfterSave('새 알고리즘을 만들고 저장했습니다.');
    return true;
  } finally {
    saving = false;
  }
});
$('new').onclick = () => {
  if (!saving) void openNewAlgorithm(languageCapabilities, documentLanguage);
};
$('open').onclick = async () => {
  const dialog = $('load-panel');
  if (saving || !dialog.open || $('open').disabled) return;
  const id = $('library').value;
  const file = $('import').files[0];
  const version = ++documentLoadVersion;
  const current = () => version === documentLoadVersion && dialog.open;
  applyingLoadVersion = version;
  updateLoadAction();
  $('load-error').hidden = true;
  try {
    if (!(await mayDiscard()) || !current()) return;
    if (file) {
      const language = languageFromFilename(file.name);
      const unavailable = unavailableLanguage(languageCapabilities, language, authenticated);
      if (unavailable) throw new Error(unavailable);
      const previous = contents();
      const source = await file.text();
      if (!current()) return;
      if (saving || hasChanged(previous))
        throw new Error(
          '파일을 읽는 동안 문서가 변경되었습니다. 현재 코드를 확인한 뒤 다시 불러오세요.',
        );
      reset({ name: file.name.replace(/\.(js|cs)$/i, ''), language, source }, 'file', file.name);
      updateDocumentUrl();
    } else if (!(await loadSavedAlgorithm(id, version))) return;
    dialog.close();
    showPanel('writing');
    notice(file ? 'PC 파일을 열었습니다.' : '저장 코드를 열었습니다.');
  } catch (error) {
    if (current()) loadError(error.message);
  } finally {
    if (applyingLoadVersion === version) {
      applyingLoadVersion = null;
      updateLoadAction();
    }
  }
};
async function loadSavedAlgorithm(id, modalVersion) {
  if (!/^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/.test(id))
    throw new Error('불러올 알고리즘 ID를 확인하세요.');
  const version = modalVersion ?? ++documentLoadVersion;
  const previous = contents();
  const response = await fetch(`/api/algorithms/${id}/source`);
  if (!response.ok)
    throw new Error(
      '저장된 코드를 불러오지 못했습니다. 삭제되었거나 접근 권한이 없을 수 있습니다.',
    );
  const encodedMetadata = response.headers.get('X-Coinhunter-Metadata');
  if (!encodedMetadata) throw new Error('저장된 코드 정보를 불러오지 못했습니다.');
  const metadata = JSON.parse(decodeURIComponent(encodedMetadata));
  const source = await response.text();
  if (metadata.validation?.detailsAvailable) {
    try {
      const latest = await api(`/api/algorithms/${id}?metadata=1`);
      if (latest.revision === metadata.revision && latest.sourceHash === metadata.sourceHash)
        metadata.validation = latest.validation;
    } catch {
      /* Source remains usable; explicit validation can reload diagnostics. */
    }
  }
  if (version !== documentLoadVersion || (modalVersion !== undefined && !$('load-panel').open))
    return false;
  if (hasChanged(previous))
    throw new Error('불러오는 동안 문서가 변경되었습니다. 현재 코드를 확인한 뒤 다시 불러오세요.');
  reset({ ...metadata, source });
  updateDocumentUrl();
  return true;
}
$('export').onclick = () => {
  const language = algorithmLanguage(documentLanguage);
  const url = URL.createObjectURL(new Blob([$('code').value], { type: language.mime }));
  const link = document.createElement('a');
  link.href = url;
  link.download =
    ($('name').value.trim() || documentName || 'algorithm').replace(/[^\p{L}\p{N}_-]/gu, '_') +
    language.extension;
  link.click();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
  $('save-feedback').textContent = '현재 편집 코드를 파일로 내보냈습니다.';
  $('save-feedback').hidden = false;
};
async function validateEditorSource() {
  savedValidationRequestId++;
  const source = $('code').value;
  const language = documentLanguage;
  const unavailable = unavailableLanguage(languageCapabilities, language, authenticated);
  if (unavailable) throw new Error(unavailable);
  const requestId = ++validationRequestId;
  $('code-error').hidden = true;
  setValidationBusy(true);
  validationStatus('pending', '변수·사용 제한과 초기화·이름 조회·이동 실행을 검사하고 있습니다…');
  try {
    editor.clearError();
    const result = await api(`/api/algorithms/validate?language=${language}`, {
      method: 'POST',
      headers: { 'Content-Type': 'text/plain; charset=utf-8' },
      body: source,
    });
    if (
      requestId !== validationRequestId ||
      source !== $('code').value ||
      language !== documentLanguage
    )
      throw new Error('검사 중 코드가 변경되었습니다. 다시 검사하세요.');
    const warnings = result.inspection?.diagnostics?.some((d) => d.severity === 'warning');
    validationStatus(
      warnings ? 'warning' : 'success',
      warnings
        ? `경고 있음 · 실행 가능 · 샘플 ${result.calls ?? 36}회 확인. 아래 진단에서 원인과 수정 방법을 확인하세요.`
        : '실행 전 검사 통과 · 변수·필수 메서드·샘플 이동 36회 확인. 모든 맵과 실행 분기를 보장하지는 않습니다.',
    );
    if (warnings) validationWarnings(result);
  } catch (error) {
    if (requestId !== validationRequestId) throw error;
    validationStatus(
      'error',
      source === $('code').value
        ? `검사 실패 · ${error.message}`
        : '검사 중 코드가 변경되었습니다. 다시 검사하세요.',
    );
    if (source === $('code').value) validationDetails(error);
    const position = diagnosticPosition(error.diagnostic, source);
    if (source === $('code').value && position) {
      showPanel('writing');
      editor.showError(position.offset);
      $('code-error').textContent = `${position.line}줄 ${position.column}열 · ${error.message}`;
      $('code-error').hidden = false;
    }
    throw error;
  } finally {
    if (requestId === validationRequestId) {
      setValidationBusy(false);
    }
  }
  return source;
}
$('validate').onclick = run(async () => {
  await validateEditorSource();
  notice('검사 결과를 확인하세요. 실제 전략과 장시간 동작은 테스트 플레이에서 확인하세요.');
});
function testPreparation(message = '', busy = Boolean(message)) {
  $('test-preparing').textContent = message;
  $('test-preparing').hidden = !message;
  $('game').hidden = Boolean(message);
  document.querySelector('.testing').setAttribute('aria-busy', String(busy));
}
async function prepareTest() {
  if (testing) throw new Error('진행 중인 경기를 종료한 뒤 다시 테스트하세요.');
  const language = documentLanguage;
  const source = await validateEditorSource();
  if (language !== documentLanguage) throw new Error('언어가 변경되었습니다. 다시 테스트하세요.');
  const payload = {
    type: 'editor-prepare',
    source,
    language,
    name: documentName,
    requestId: ++testRequestId,
  };
  preparedRequest = payload;
  testPreparation('현재 편집 코드로 테스트를 준비하고 있습니다…');
  showPanel('testing');
  if (testReady) $('game').contentWindow.postMessage(payload, location.origin);
  else {
    pendingTest = payload;
    if (!$('game').hasAttribute('src')) $('game').src = '/game?editor=1';
  }
}
$('testing-view').onclick = run(async () => {
  if (testing) showPanel('testing');
  else await prepareTest();
});
window.addEventListener('message', (event) => {
  if (event.origin !== location.origin || event.source !== $('game').contentWindow || !event.data)
    return;
  if (event.data.type === 'editor-back') {
    returnToEditor();
    return;
  }
  if (event.data.type === 'editor-state') {
    testing = Boolean(event.data.active);
    const label = testing ? '진행 중 테스트 보기' : '현재 코드로 테스트';
    $('testing-view').setAttribute('aria-label', label);
    $('testing-view').dataset.tooltip = label;
    refreshTestCodeState();
  }
  if (
    event.data.type === 'editor-prepared' &&
    event.data.requestId === preparedRequest?.requestId
  ) {
    testSource = preparedRequest.source;
    testLanguage = preparedRequest.language;
    preparedRequest = null;
    testPreparation();
    refreshTestCodeState();
  }
  if (
    event.data.type === 'editor-prepare-failed' &&
    event.data.requestId === preparedRequest?.requestId
  ) {
    preparedRequest = null;
    pendingTest = null;
    testPreparation(`테스트를 준비하지 못했습니다. ${event.data.message}`, false);
    notice(event.data.message);
  }
  if (event.data.type === 'editor-ready') {
    testReady = true;
    if (pendingTest) {
      $('game').contentWindow.postMessage(pendingTest, location.origin);
      pendingTest = null;
    }
  }
  if (event.data.type === 'editor-feedback') notice(event.data.message);
});
window.addEventListener('beforeunload', (event) => {
  if (!leavingWorkbench && (saving || hasUnsavedChanges())) {
    event.preventDefault();
    event.returnValue = '';
  }
});
window.addEventListener('pagehide', (event) => {
  if (event.persisted && (saving || hasUnsavedChanges())) leavingWorkbench = true;
});
window.addEventListener('pageshow', (event) => {
  if (event.persisted && leavingWorkbench && (saving || hasUnsavedChanges())) {
    location.reload();
    return;
  }
  leavingWorkbench = false;
});
try {
  const session = await accountBar();
  authenticated = Boolean(session.user);
  if (!session.user) {
    notice('로그인 후 알고리즘을 작성할 수 있습니다. 목업 로그인은 로컬 개발 전용입니다.');
  } else {
    try {
      languageCapabilities = await api('/api/languages');
    } catch {
      languageCapabilities = DEFAULT_CAPABILITIES;
    }
    const initialLanguage =
      ALGORITHM_LANGUAGES.find(
        (item) => !unavailableLanguage(languageCapabilities, item.id, authenticated),
      )?.id || 'javascript';
    const selectedId = new URLSearchParams(location.search).get('algorithmId');
    reset({ language: initialLanguage, source: emptyAlgorithmFor(initialLanguage) });
    await library();
    let loadError;
    if (selectedId !== null) {
      try {
        await loadSavedAlgorithm(selectedId);
      } catch (error) {
        loadError = error.message;
      }
    }
    $('workbench').hidden = false;
    promptAssistant = initializePromptAssistant({
      source: () => $('code').value,
      priorities: () => [...priorityIds],
      language: () => documentLanguage,
      onContractChange: renderCSharpGuidance,
      emptyAlgorithm: () => emptyAlgorithmFor(documentLanguage),
    });
    applyAiWidth();
    new ResizeObserver(applyAiWidth).observe(aiLayout);
    if (selectedId !== null) {
      showPanel('writing');
      notice(loadError || '선택한 저장 알고리즘을 열었습니다.');
    } else
      notice(
        `프롬프트를 복사해 사용하는 AI에 전달하세요. 받은 ${algorithmLanguage(documentLanguage).name} 코드는 편집기에 붙여 넣고 코드 검사·테스트를 진행하세요.`,
      );
  }
} catch (error) {
  notice(error.message);
}
