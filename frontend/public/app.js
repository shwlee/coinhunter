import {
  CHARACTERS,
  DEFAULT_CHARACTER,
  characterFor,
  isPlayableCharacter,
} from './shared/characters.js';
import { loadCharacters, drawCharacter, drawDirectionalCharacter } from './character-renderer.js';
import { renderPodium } from './podium.js';
import { api, accountBar, loadAccountList } from './account.js';
import { renderResultAnalysis } from './result-analysis.js';
import { renderLeaderboard } from './leaderboard.js';
import { loadCoins, drawCoin, drawCoinPickup, drawCoinSample } from './coin-renderer.js';
import { GamePresentation } from './game-presentation.js';
import {
  ALGORITHM_LANGUAGES,
  DEFAULT_CAPABILITIES,
  algorithmLanguage,
  languageFromFilename,
  unavailableLanguage,
  diagnosticPosition,
} from './algorithm-languages.js';
const presentation = new GamePresentation();
const $ = (id) => document.getElementById(id);
const testMode =
  window.parent !== window && new URLSearchParams(location.search).get('editor') === '1';
const matchStorageKey = testMode ? 'coinhunter-test-match' : 'coinhunter-match';
const requestedOpponent = new URLSearchParams(location.search).get('opponentHistoryId');
if (testMode) {
  document.body.classList.add('test-game', 'embedded-game');
  $('dummy-count').value = '0';
  $('test-editor-back').hidden = false;
  $('test-editor-back').onclick = () =>
    window.parent.postMessage({ type: 'editor-back' }, location.origin);
}
let selectedCharacter = DEFAULT_CHARACTER;
let charactersReady = false;
let setupStep = 'file';
const setupSteps = ['file', 'settings', 'character', 'position'];
const setupProgressSteps = [...setupSteps, 'start'];
const stepTitles = [
  '알고리즘을 선택하세요',
  '맵과 경기 옵션을 설정하세요',
  '함께할 캐릭터를 선택하세요',
  '시작 위치를 선택하세요',
];
let selectedStartSlot = 0;
let codeInputMode = null;
let sourceLanguage = 'javascript';
let languageCapabilities = DEFAULT_CAPABILITIES;
let validatingFile = false;
let fileLoadVersion = 0;
let refreshingLibrary = false;
let savedCodeRequest = null;
let countdownPlayers = null;
let finishStage = null;
let finishTimer = null;
let analysisOpen = false;
let hurryAnnounced = false;
let hurryTimer = null;
const startNames = ['왼쪽 위', '오른쪽 위', '왼쪽 아래', '오른쪽 아래'];
try {
  const saved = localStorage.getItem('coinhunter-character');
  if (isPlayableCharacter(saved)) selectedCharacter = saved;
} catch {
  /* Browser storage can be disabled. */
}
for (const character of CHARACTERS.filter((c) => c.playable)) {
  const label = document.createElement('label');
  label.className = `character-card ${character.id}`;
  label.innerHTML = `<input type="radio" name="character" value="${character.id}" aria-label="${character.name}"><span class="character-art"><canvas width="180" height="200" aria-hidden="true"></canvas></span><span class="character-name">${character.name}<span class="selection-mark" aria-hidden="true">✓</span></span><span class="character-description">${character.description}</span>`;
  const input = label.querySelector('input');
  input.checked = character.id === selectedCharacter;
  input.addEventListener('change', () => {
    selectedCharacter = character.id;
    try {
      localStorage.setItem('coinhunter-character', selectedCharacter);
    } catch {
      /* Optional preference. */
    }
  });
  $('character-options').append(label);
}
const colors = ['#b6f36e', '#72bcff', '#ffac86', '#c5a2ff'];
const itemIcons = ['👟', '🔨', '💵', '🎲'];
const effectNames = ['신발', '망치', 'x2', '점프'];
const canvas = $('board');
const ctx = canvas.getContext('2d');
let maps = [],
  source = '',
  savedAlgorithm = null,
  historyId = '',
  history = [],
  loggedIn = false,
  refreshHistory = async () => {},
  refreshLibrary = async () => {},
  game = null,
  matchId = null,
  events = null,
  lastLogKey = '',
  busy = false;

function setError(message) {
  $('error-message').textContent = message;
}
function fileValidation(message = '', error = false) {
  $('file-validation').textContent = message;
  $('file-validation').hidden = !message;
  $('file-validation').classList.toggle('error', error);
}
function savedCodeStatus(message = '', error = false) {
  const status = $('saved-code-status');
  status.textContent = message;
  status.hidden = !message;
  status.classList.toggle('error', error);
}
function active() {
  return game && (game.status === 'playing' || game.status === 'hurryup');
}
const matchMode = () => $('match-mode').value;
const isDuel = () => matchMode() !== 'practice';
let registeredOpponents = [];
let loadingOpponents = false;
let opponentLoadError = '';
const selectedOpponent = () =>
  registeredOpponents.find((item) => item.id === $('registered-select').value);
const botCounts = { practice: 3, duel: 0, 'public-duel': 0 };
const filesReady = () =>
  Boolean(
    source &&
    !(savedAlgorithm && refreshingLibrary) &&
    (!isDuel() ||
      (loggedIn && (matchMode() === 'duel' ? historyId : !loadingOpponents && selectedOpponent()))),
  );
function controls() {
  const locked = busy || active();
  const useSaved = codeInputMode === 'saved';
  const localUnavailable = !$('algorithm-file').accept;
  const libraryLocked =
    locked || !$('saved-code-dialog').open || refreshingLibrary || savedCodeRequest;
  if (window.parent !== window)
    window.parent.postMessage(
      { type: 'editor-state', active: Boolean(busy || active()) },
      location.origin,
    );
  $('start-button').disabled =
    !filesReady() || !charactersReady || setupStep !== 'position' || busy || active();
  $('start-button').textContent = busy ? '준비 중…' : testMode ? '테스트 시작 →' : '게임 시작 →';
  $('stop-button').hidden = !active();
  $('registered-select').disabled = locked || loadingOpponents;
  $('registered-refresh').disabled = locked || loadingOpponents;
  for (const id of [
    'match-mode',
    'history-select',
    'history-refresh',
    'map-select',
    'dummy-count',
    'black-matter',
    'destroy-walls',
  ])
    $(id).disabled = locked;
  $('choose-saved-code').disabled = locked || !loggedIn;
  $('choose-local-code').disabled = locked || localUnavailable;
  $('algorithm-file').disabled = locked || useSaved || localUnavailable;
  $('saved-current').disabled = Boolean(libraryLocked);
  $('refresh-library').disabled = Boolean(libraryLocked);
  $('submit-saved-code').disabled = Boolean(
    libraryLocked || !$('saved-current').value || $('saved-current').selectedOptions[0]?.disabled,
  );
  $('character-options').disabled = busy || active();
  $('position-options').disabled = busy || active();
  $('position-next').disabled = !charactersReady || busy || active();
  $('character-back').disabled = busy || active();
  $('file-next').disabled = !filesReady() || busy || active();
  $('edit-selected-algorithm').disabled = locked || !useSaved || !savedAlgorithm;
  $('edit-selected-algorithm').hidden = !savedAlgorithm;
  $('file-next').textContent = validatingFile ? '검사 중…' : '다음 →';
  const missingSelection = !testMode && isDuel() && !filesReady() && !busy && !active();
  $('file-next-reason').hidden = !missingSelection;
  $('file-next-reason').textContent = missingSelection
    ? !history.length
      ? '완료한 경기 기록이 없습니다. 로그인 상태에서 게임을 한 번 진행한 뒤 다시 선택하세요.'
      : history.every((entry) =>
            unavailableLanguage(languageCapabilities, entry.language || 'javascript', loggedIn),
          )
        ? '현재 서버에서 실행할 수 있는 이전 경기 알고리즘이 없습니다.'
        : !source
          ? '현재 알고리즘 파일이나 저장 코드를 먼저 선택하세요.'
          : '대결할 이전 경기 기록을 선택하면 다음으로 진행할 수 있습니다.'
    : '';
  if (missingSelection && matchMode() === 'public-duel') {
    $('file-next-reason').textContent = loadingOpponents
      ? '대결 상대를 불러오는 중입니다.'
      : opponentLoadError ||
        (!registeredOpponents.length
          ? '현재 실행할 수 있는 등록 상대가 없습니다.'
          : !source
            ? '내 알고리즘을 먼저 선택하세요.'
            : '대결 상대를 선택하면 다음으로 진행할 수 있습니다.');
  }
  $('settings-next').disabled =
    !filesReady() || !maps.length || !charactersReady || busy || active();
  for (const id of ['file-back', 'settings-back']) $(id).disabled = busy || active();
}
function refreshLanguageUi() {
  const supported = ALGORITHM_LANGUAGES.filter(
    (item) => !unavailableLanguage(languageCapabilities, item.id, loggedIn),
  );
  $('algorithm-file').accept = supported.map((item) => item.extension).join(',');
  $('file-label').hidden = !source;
  $('file-help').hidden = supported.length > 0;
  $('algorithm-language-status').textContent = source ? algorithmLanguage(sourceLanguage).name : '';
  $('algorithm-language-status').hidden = !source;
  $('algorithm-samples').hidden = supported.length === 0;
  $('game-example').hidden = !supported.some((item) => item.id === 'javascript');
  $('csharp-example').hidden = !supported.some((item) => item.id === 'csharp');
}
function updateArenaHeading() {
  const choosingMap = setupStep === 'file' || setupStep === 'settings';
  const useSetupLayout = !testMode && !countdownPlayers && (!game || game.status === 'ready');
  $('arena').toggleAttribute('data-setup-layout', useSetupLayout);
  $('arena-heading').hidden = useSetupLayout && choosingMap;
}
function showSetupProgress(step) {
  $('setup-progress').hidden = testMode;
  const currentStep = setupProgressSteps.indexOf(step);
  for (const [index, name] of setupProgressSteps.entries()) {
    const marker = $(`${name}-progress`);
    marker.classList.toggle('is-complete', index < currentStep);
    if (index === currentStep) marker.setAttribute('aria-current', 'step');
    else marker.removeAttribute('aria-current');
  }
}
function showSetupStep(step) {
  if (busy || active()) return;
  if (testMode) step = 'position';
  else if (step !== 'file' && !filesReady()) step = 'file';
  setupStep = step;
  updateArenaHeading();
  $('setup-form').hidden = false;
  showSetupProgress(step);
  $('play-again').hidden = true;
  $('replay-hint').hidden = true;
  $('result-podium').hidden = true;
  $('result-actions').hidden = true;
  $('result-analysis').hidden = true;
  analysisOpen = false;
  $('arena-overlay').classList.remove('show-results');
  const currentStep = setupSteps.indexOf(step);
  for (const name of setupSteps) $(`${name}-step`).hidden = name !== step;
  const corners = isDuel() ? [selectedStartSlot, 3 - selectedStartSlot] : [selectedStartSlot];
  const botCorners = [0, 1, 2, 3]
    .filter((slot) => !corners.includes(slot))
    .slice(0, Number($('dummy-count').value));
  $('position-summary').textContent = [
    `${characterFor(selectedCharacter).name} · ${startNames[selectedStartSlot]}에서 시작`,
    ...(isDuel() ? [`상대 · ${startNames[corners[1]]}`] : []),
    ...botCorners.map((slot, index) => `봇 ${index + 1} · ${startNames[slot]}`),
  ].join(' / ');
  $('arena-message').querySelector('strong').textContent = stepTitles[currentStep];
  $('arena-message').querySelector('p').hidden = false;
  $('arena-message').querySelector('p').textContent =
    step === 'file'
      ? '샘플 파일을 내려받거나 지원하는 알고리즘 파일을 올리세요.'
      : '선택한 값은 이전 단계로 돌아가도 유지됩니다.';
  if (testMode) {
    $('settings-step').hidden = false;
    $('arena-message').querySelector('strong').textContent = '테스트 설정';
    $('arena-message').querySelector('p').textContent = source
      ? '맵과 시작 위치를 선택하세요.'
      : '작업실에서 현재 코드를 전달해 주세요.';
    $('position-summary').textContent = `${startNames[selectedStartSlot]} · 캐릭터 자동 배정`;
  }
  controls();
}
$('play-again').addEventListener('click', () => {
  if (busy || active()) return;
  events?.close();
  events = null;
  matchId = null;
  sessionStorage.removeItem(matchStorageKey);
  setError('');
  renderLogs([]);
  setupStep = 'file';
  preview();
  if (loggedIn) refreshHistory().catch((error) => setError(error.message));
  $(codeInputMode === 'saved' ? 'choose-saved-code' : 'choose-local-code').focus();
});
$('analysis-toggle').addEventListener('click', () => {
  if (game?.status !== 'finished' || finishStage !== 'results') return;
  analysisOpen = !analysisOpen;
  renderInfo();
  if (analysisOpen) $('result-analysis').focus();
});
for (const [id, step] of [
  ['file-back', 'file'],
  ['settings-next', 'character'],
  ['settings-back', 'settings'],
]) {
  $(id).addEventListener('click', () => {
    showSetupStep(step);
    $(`${step}-step`).querySelector('input,select,button').focus();
  });
}
$('file-next').addEventListener('click', async () => {
  if (!filesReady() || busy || active()) return;
  busy = true;
  validatingFile = true;
  controls();
  setError('');
  fileValidation('알고리즘의 문법과 실행 결과를 검사하고 있습니다…');
  let passed = false;
  try {
    await api(`/api/game/validate?language=${sourceLanguage}`, {
      method: 'POST',
      headers: { 'Content-Type': 'text/plain; charset=utf-8' },
      body: source,
    });
    passed = true;
    fileValidation('알고리즘 검사 통과');
  } catch (error) {
    const diagnostic = diagnosticPosition(error.diagnostic, source);
    const position = diagnostic ? ` (${diagnostic.line}행 ${diagnostic.column}열)` : '';
    fileValidation(`${error.message}${position} · 코드를 수정하거나 다른 파일을 선택하세요.`, true);
  } finally {
    busy = false;
    validatingFile = false;
    controls();
  }
  if (passed) {
    showSetupStep('settings');
    $('settings-step').querySelector('input,select,button').focus();
  }
});
$('position-next').addEventListener('click', () => {
  showSetupStep('position');
  document.querySelector('input[name="start-slot"]:checked').focus();
});
$('character-back').addEventListener('click', () => {
  showSetupStep('character');
  document.querySelector('input[name="character"]:checked').focus();
});
for (const input of document.querySelectorAll('input[name="start-slot"]')) {
  input.addEventListener('change', () => {
    selectedStartSlot = Number(input.value);
    showSetupStep('position');
  });
}
function clearSelectedCode() {
  source = '';
  savedAlgorithm = null;
  $('file-label').textContent = '';
  refreshLanguageUi();
  fileValidation();
}
function selectCodeInput(mode) {
  if (codeInputMode === mode) return;
  codeInputMode = mode;
  fileLoadVersion++;
  $('algorithm-file').value = '';
  $('choose-saved-code').setAttribute('aria-pressed', String(mode === 'saved'));
  $('choose-local-code').setAttribute('aria-pressed', String(mode === 'local'));
  clearSelectedCode();
  setError('');
  controls();
}
function useCode({ text, name, language, algorithm = null }) {
  source = text;
  savedAlgorithm = algorithm;
  sourceLanguage = language;
  $('file-label').textContent = name;
  refreshLanguageUi();
  fileValidation();
  setError('');
  controls();
}
async function loadFile(file, { language: expectedLanguage = null } = {}) {
  if (busy || active() || !file) return;
  const version = ++fileLoadVersion;
  clearSelectedCode();
  controls();
  let language;
  try {
    language = languageFromFilename(file.name);
    if (expectedLanguage && expectedLanguage !== language)
      throw new Error('파일과 알고리즘 언어가 일치하지 않습니다.');
    const reason = unavailableLanguage(languageCapabilities, language, loggedIn);
    if (reason) throw new Error(reason);
  } catch (error) {
    setError(error.message);
    controls();
    return;
  }
  let text;
  try {
    text = await file.text();
  } catch {
    if (version === fileLoadVersion) setError('파일을 읽지 못했습니다. 다른 파일을 선택하세요.');
    return;
  }
  if (version !== fileLoadVersion) return;
  useCode({ text, name: file.name, language });
}
$('choose-local-code').addEventListener('click', () => {
  selectCodeInput('local');
  const input = $('algorithm-file');
  input.value = '';
  input.click();
});
$('algorithm-file').addEventListener('change', (event) => {
  const file = event.target.files[0];
  if (!file || busy || active()) return;
  selectCodeInput('local');
  void loadFile(file);
});
$('edit-selected-algorithm').addEventListener('click', () => {
  const id = savedAlgorithm?.id;
  if (loggedIn && id && !busy && !active())
    location.assign(`/editor?algorithmId=${encodeURIComponent(id)}`);
});
$('history-select').addEventListener('change', () => {
  historyId = $('history-select').value;
  controls();
});
async function refreshOpponents() {
  if (loadingOpponents) return;
  loadingOpponents = true;
  opponentLoadError = '';
  const select = $('registered-select');
  const selected = select.value;
  controls();
  try {
    const [{ opponents }] = await Promise.all([
      api('/api/algorithm-opponents'),
      languageSettingsReady,
    ]);
    registeredOpponents = opponents.filter(
      (item) => !unavailableLanguage(languageCapabilities, item.language, loggedIn),
    );
  } catch (error) {
    registeredOpponents = [];
    opponentLoadError = error.message;
  } finally {
    select.replaceChildren(
      new Option('상대를 선택하세요', ''),
      ...registeredOpponents.map(
        (item) =>
          new Option(
            `${item.nickname} · ${item.name} · ${algorithmLanguage(item.language).name}`,
            item.id,
          ),
      ),
    );
    if (registeredOpponents.some((item) => item.id === selected)) select.value = selected;
    loadingOpponents = false;
    controls();
  }
}
$('registered-select').addEventListener('change', () => {
  setError('');
  controls();
});
$('registered-refresh').addEventListener('click', refreshOpponents);
function renderBotSettings() {
  const count = Number($('dummy-count').value);
  const participants = ['나', ...(isDuel() ? ['상대'] : []), ...(count ? [`봇 ${count}명`] : [])];
  $('participant-summary').textContent =
    `${participants.join(' + ')} · 총 ${1 + Number(isDuel()) + count}명`;
  document.querySelector('.dummy-note').hidden = count === 0;
}
$('dummy-count').addEventListener('change', () => {
  botCounts[matchMode()] = Number($('dummy-count').value);
  renderBotSettings();
});
$('match-mode').addEventListener('change', () => {
  $('opponent-history').hidden = matchMode() !== 'duel';
  $('opponent-registration').hidden = matchMode() !== 'public-duel';
  $('dummy-count').options[3].hidden = isDuel();
  $('dummy-count').options[3].disabled = isDuel();
  $('dummy-count').value = botCounts[matchMode()];
  $('duel-note').hidden = !isDuel();
  renderBotSettings();
  setError('');
  controls();
  if (matchMode() === 'public-duel') void refreshOpponents();
});
$('map-select').addEventListener('change', preview);

function preview() {
  const map = maps.find((map) => map.id === $('map-select').value);
  if (!map) return;
  clearTimeout(finishTimer);
  finishTimer = null;
  finishStage = null;
  hurryAnnounced = false;
  $('game-over').hidden = true;
  $('arena-overlay').classList.remove('show-game-over');
  game = {
    ...map,
    items: [-1, -1, -1, -1],
    players: [],
    status: 'ready',
    remainingMs: map.settings.runningTimeMs,
  };
  presentation.reset(game);
  $('arena-title').textContent = map.name;
  $('map-size').textContent = `${map.columns} × ${map.rows}`;
  renderInfo();
  showSetupStep(setupStep);
}

let preparation = null;
const cancelPreparation = $('cancel-preparation');
const loadingTitle = $('match-loading-title');
const loadingMessage = $('match-loading-message');
cancelPreparation.addEventListener('click', () => {
  if (!preparation || preparation.signal.aborted) return;
  cancelPreparation.disabled = true;
  loadingTitle.textContent = '게임 준비를 취소하고 있습니다';
  loadingMessage.textContent = '시작 위치 선택으로 돌아가는 중입니다.';
  preparation.abort();
});

$('setup-form').addEventListener('submit', async (event) => {
  event.preventDefault();
  if (!filesReady() || !charactersReady || setupStep !== 'position' || busy || active()) return;
  busy = true;
  if (testMode) {
    const playable = CHARACTERS.filter((character) => character.playable);
    selectedCharacter = playable[Math.floor(Math.random() * playable.length)].id;
  }
  controls();
  setError('');
  events?.close();
  const overlay = $('arena-overlay');
  overlay.classList.add('preparing-match');
  showSetupProgress('start');
  $('match-loading').hidden = false;
  const controller = new AbortController();
  preparation = controller;
  // getRandomValues is available on an HTTP intranet as well as on HTTPS.
  const hex = Array.from(crypto.getRandomValues(new Uint8Array(16)), (byte) =>
    byte.toString(16).padStart(2, '0'),
  ).join('');
  const requestKey = `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
  cancelPreparation.disabled = false;
  loadingTitle.textContent = '게임을 준비하고 있습니다';
  loadingMessage.textContent = '알고리즘을 확인하고 게임판을 불러오고 있습니다.';
  cancelPreparation.focus();
  const selected = savedAlgorithm;
  let preparedId;
  let chooseAgain = false;
  try {
    const options = {
      characterId: selectedCharacter,
      language: sourceLanguage,
      startSlot: selectedStartSlot,
      mapId: $('map-select').value,
      mode: testMode ? 'practice' : matchMode(),
      opponentHistoryId: !testMode && matchMode() === 'duel' ? historyId : undefined,
      opponentRegistrationId:
        !testMode && matchMode() === 'public-duel' ? selectedOpponent()?.id : undefined,
      opponentRegistrationVersion:
        !testMode && matchMode() === 'public-duel' ? selectedOpponent()?.revision : undefined,
      dummyCount: testMode ? 0 : Number($('dummy-count').value),
      blackMatter: !testMode && $('black-matter').checked,
      destroyWalls: !testMode && $('destroy-walls').checked,
    };
    const prepared = await api(
      '/api/matches/prepare',
      selected
        ? {
            method: 'POST',
            signal: controller.signal,
            headers: { 'Idempotency-Key': requestKey },
            body: JSON.stringify({
              ...options,
              algorithmId: selected.id,
              algorithmRevision: selected.revision,
            }),
          }
        : {
            method: 'POST',
            signal: controller.signal,
            headers: {
              'Content-Type': 'text/plain; charset=utf-8',
              'X-Coinhunter-Options': JSON.stringify(options),
              'Idempotency-Key': requestKey,
            },
            body: source,
          },
    );
    if (controller.signal.aborted) throw controller.signal.reason;
    preparation = null;
    preparedId = prepared.id;
    if (prepared.state !== 'prepared' || !preparedId)
      throw new Error('게임 준비 상태를 확인할 수 없습니다.');
    overlay.classList.remove('preparing-match');
    $('match-loading').hidden = true;
    $('setup-progress').hidden = true;
    if (!testMode) {
      if (!Array.isArray(prepared.players) || !prepared.players.length)
        throw new Error('준비된 경기의 참가자 정보를 확인할 수 없습니다.');
      countdownPlayers = prepared.players;
      overlay.classList.add('counting-down');
      renderInfo();
      drawBoard();
      $('start-countdown').hidden = false;
      for (const label of ['3', '2', '1', '시작!']) {
        $('countdown-number').textContent = label;
        await new Promise((resolve) => setTimeout(resolve, 1000));
      }
    }
    $('start-countdown').hidden = true;
    overlay.hidden = true;
    await api(`/api/matches/${preparedId}/start`, { method: 'POST' });
    matchId = preparedId;
    sessionStorage.setItem(matchStorageKey, matchId);
    connect();
  } catch (error) {
    overlay.hidden = false;
    if (countdownPlayers) {
      countdownPlayers = null;
      renderInfo();
    }
    if (controller.signal.aborted) {
      try {
        await api(`/api/matches/prepare/${requestKey}`, { method: 'DELETE' });
      } catch {
        setError('게임 준비 취소를 확인하지 못했습니다. 잠시 후 다시 시도하세요.');
      }
    } else {
      showSetupProgress(setupStep);
      if (error.code === 'opponent_unavailable') {
        $('registered-select').value = '';
        showSetupStep('file');
        void refreshOpponents().then(() => $('registered-select').focus());
      }
      chooseAgain =
        Boolean(selected) &&
        ['match_algorithm_unavailable', 'match_algorithm_changed'].includes(error.code);
      if (chooseAgain) {
        clearSelectedCode();
        fileValidation(error.message, true);
      } else setError(error.message);
      if (preparedId)
        void fetch(`/api/matches/${preparedId}`, { method: 'DELETE' }).catch(() => {});
    }
  } finally {
    preparation = null;
    $('match-loading').hidden = true;
    $('start-countdown').hidden = true;
    overlay.classList.remove('preparing-match', 'counting-down');
    busy = false;
    if (chooseAgain) {
      showSetupStep('file');
      $('choose-saved-code').focus();
      void refreshLibrary().catch((error) => setError(error.message));
    } else {
      if (controller.signal.aborted) showSetupProgress(setupStep);
      controls();
      if (controller.signal.aborted) $('start-button').focus();
    }
  }
});

function connect() {
  events?.close();
  events = new EventSource(`/api/matches/${matchId}/events`);
  events.addEventListener('snapshot', (event) => {
    const data = JSON.parse(event.data);
    if (!presentation.push(data, performance.now())) return;
    if (data.game.mapId !== game?.mapId) {
      const map = maps.find((item) => item.id === data.game.mapId);
      if (map) $('arena-title').textContent = map.name;
    }
    game = data.game;
    if (game.status !== 'ready') countdownPlayers = null;
    selectedStartSlot = game.players[0]?.startSlot ?? 0;
    for (const input of document.querySelectorAll('input[name="start-slot"]'))
      input.checked = Number(input.value) === selectedStartSlot;
    const characterId = game.players[0]?.characterId;
    if (isPlayableCharacter(characterId)) {
      selectedCharacter = characterId;
      for (const input of document.querySelectorAll('input[name="character"]'))
        input.checked = input.value === characterId;
    }
    renderInfo();
    renderLogs(data.logs);
    controls();
    if (game.status === 'finished') {
      events.close();
      sessionStorage.removeItem(matchStorageKey);
      if (loggedIn) refreshHistory().catch((error) => setError(error.message));
    }
  });
  events.onopen = () => setError('');
  events.onerror = () => setError('경기 연결을 다시 시도하고 있습니다.');
}
$('stop-button').addEventListener('click', async () => {
  if (!matchId) return;
  $('stop-button').disabled = true;
  try {
    const response = await fetch(`/api/matches/${matchId}`, { method: 'DELETE' });
    if (!response.ok) throw new Error((await response.json()).error);
  } catch (error) {
    setError(error.message);
  } finally {
    $('stop-button').disabled = false;
  }
});

function renderInfo() {
  updateArenaHeading();
  const preparing = game.status === 'ready';
  $('match-logs').hidden = preparing;
  const hurry = game.status === 'hurryup';
  $('arena').classList.toggle('hurry-phase', hurry);
  if (hurry && !hurryAnnounced) {
    hurryAnnounced = true;
    $('hurry-banner').hidden = false;
    hurryTimer = setTimeout(() => {
      $('hurry-banner').hidden = true;
      hurryTimer = null;
    }, 1000);
  } else if (!hurry) {
    clearTimeout(hurryTimer);
    hurryTimer = null;
    $('hurry-banner').hidden = true;
  }
  $('game-status').textContent = {
    ready: '준비',
    playing: '진행 중',
    hurryup: 'HURRY UP',
    finished: '경기 종료',
  }[game.status];
  $('live-dot').classList.toggle('active', active());
  $('timer').classList.toggle('hurry', game.status === 'hurryup');
  const seconds = Math.ceil(game.remainingMs / 1000);
  $('timer').textContent =
    `${String(Math.floor(seconds / 60)).padStart(2, '0')}:${String(seconds % 60).padStart(2, '0')}`;
  $('test-score').hidden = !testMode;
  if (testMode) {
    const score = (game.players[0]?.score ?? 0).toLocaleString('ko-KR');
    if ($('test-score-value').textContent !== score) $('test-score-value').textContent = score;
    const execution = game.players[0]?.executionState;
    $('test-execution-state').textContent =
      execution === 'resetting' ? ' · 재준비 중' : execution === 'disabled' ? ' · 실행 중단' : '';
    $('test-execution-state').title =
      execution === 'disabled'
        ? '반복 실패나 재초기화 실패로 실행을 중단했습니다. 작업실에서 코드 검사와 출력 정보를 확인하세요.'
        : execution === 'resetting'
          ? '멤버 상태를 초기화하고 현재 게임 위치에서 재개합니다.'
          : '';
  }
  const overlay = $('arena-overlay');
  overlay.hidden = active();
  if (!preparing) $('setup-progress').hidden = true;
  if (testMode) {
    if (game.status === 'finished') {
      showSetupStep('position');
      $('arena-message').querySelector('strong').textContent = '테스트 종료';
      $('arena-message').querySelector('p').textContent =
        `${game.players[0]?.score ?? 0}점 · 코드를 수정하거나 설정을 바꿔 다시 실행하세요.`;
    }
    return;
  }
  if (game.status === 'finished') {
    if (finishStage === null) {
      finishStage = 'message';
      finishTimer = setTimeout(() => {
        finishTimer = null;
        if (game?.status !== 'finished' || finishStage !== 'message') return;
        finishStage = 'results';
        renderInfo();
      }, 3000);
    }
    const showingMessage = finishStage === 'message';
    $('game-over').hidden = !showingMessage;
    $('result-podium').hidden = showingMessage || analysisOpen;
    $('result-analysis').hidden = showingMessage || !analysisOpen;
    $('result-actions').hidden = showingMessage;
    $('analysis-toggle').textContent = analysisOpen ? '포디엄 보기' : '결과 분석';
    $('analysis-toggle').setAttribute('aria-expanded', String(analysisOpen));
    overlay.classList.toggle('show-game-over', showingMessage);
    overlay.classList.toggle('show-results', !showingMessage);
    if (!showingMessage) {
      if (analysisOpen) renderResultAnalysis($('result-analysis'), game.players);
      else renderPodium($('result-podium'), game.players);
    }
    $('setup-form').hidden = true;
    $('play-again').hidden = showingMessage;
    $('replay-hint').hidden = showingMessage;
    const message = $('arena-message');
    const title = message.querySelector('strong');
    const completed = game.reason === 'coins-collected';
    title.textContent = completed ? '최종 경기 결과' : '경기를 종료했습니다';
    const detail = message.querySelector('p');
    const rival = game.players.find((player) => ['previous', 'opponent'].includes(player.role));
    const myScore = game.players[0]?.score ?? 0;
    detail.textContent = completed
      ? rival
        ? `대결 ${myScore === rival.score ? '무승부' : myScore > rival.score ? '승리' : '패배'} · ${myScore} 대 ${rival.score}`
        : ''
      : ({
          'user-stopped': '',
          'recording-failure': '경기 기록 저장에 실패해 경기를 종료했습니다.',
          'resource-memory-limit': '실행 메모리 한도를 초과해 경기를 종료했습니다.',
          'runtime-failure': '실행 환경 오류로 경기가 종료되었습니다.',
          'all-players-disabled':
            '모든 알고리즘의 실행이 중단되었습니다. 작업실에서 실패 원인과 코드를 확인하세요.',
          'runner-cleanup-unconfirmed':
            '실행기 자원 회수를 확인하지 못해 게임을 종료했습니다. 운영자 확인이 필요합니다.',
          'resource-cleanup-unconfirmed':
            '실행기 자원 회수를 확인하지 못해 게임을 종료했습니다. 운영자 확인이 필요합니다.',
        }[game.reason] ?? '경기가 정상적으로 끝나지 않아 승패를 판정할 수 없습니다.');
    detail.hidden = !detail.textContent;
  }
  $('rank-panel').hidden = preparing && !countdownPlayers;
  $('rank-heading').textContent = game.status === 'finished' ? '최종 순위' : '실시간 순위';
  renderLeaderboard($('scoreboard'), preparing ? (countdownPlayers ?? []) : game.players, {
    colors,
    effectNames,
    waitingForStart: preparing && Boolean(countdownPlayers),
  });
}
let latestLogs = [];
let logMatchId;
const clearedTurns = new Map();
$('clear-logs').addEventListener('click', () => {
  for (const log of latestLogs)
    clearedTurns.set(log.player, Math.max(clearedTurns.get(log.player) ?? -1, log.turn));
  lastLogKey = '';
  renderLogs(latestLogs);
});
$('log-autoscroll').addEventListener('change', () => {
  if ($('log-autoscroll').checked) $('debug-output').scrollTop = $('debug-output').scrollHeight;
});
function renderLogs(logs) {
  if (logMatchId !== matchId) {
    logMatchId = matchId;
    clearedTurns.clear();
    lastLogKey = '';
  }
  latestLogs = logs;
  logs = logs.filter((log) => log.turn > (clearedTurns.get(log.player) ?? -1));
  const key = JSON.stringify(logs);
  if (key === lastLogKey) return;
  lastLogKey = key;
  $('log-count').textContent = `${logs.length} EVENTS`;
  const scrollTop = $('debug-output').scrollTop;
  $('debug-output').textContent = logs.length
    ? logs
        .map((log) => {
          const title = `[P${log.player + 1} / ${log.turn}턴 / ${log.elapsedMs}ms] ${log.status}${log.direction === -1 ? ' · 제자리 패널티' : ''}`;
          return (
            title +
            (log.lines.length ? '\n  ' + log.lines.join('\n  ') : '') +
            (log.dropped ? `\n  … ${log.dropped}개 출력 생략` : '')
          );
        })
        .join('\n')
    : '표시할 출력이 없습니다. debug.print로 전략을 확인하세요.';
  $('debug-output').scrollTop = $('log-autoscroll').checked
    ? $('debug-output').scrollHeight
    : scrollTop;
}

function roundRect(x, y, w, h, r, fill) {
  ctx.fillStyle = fill;
  ctx.beginPath();
  ctx.roundRect(x, y, w, h, r);
  ctx.fill();
}
function draw() {
  requestAnimationFrame(draw);
  drawBoard();
}
function drawBoard() {
  const view = presentation.sample(performance.now());
  const game = view?.game;
  if (!game) return;
  // Preparation fully covers the board. Avoid animating hidden tiles and coins.
  if (game.status === 'ready' && !$('arena-overlay').classList.contains('counting-down')) return;
  const cell = 64,
    pad = 24;
  const width = game.columns * cell + pad * 2,
    height = game.rows * cell + pad * 2;
  if (canvas.width !== width || canvas.height !== height) {
    canvas.width = width;
    canvas.height = height;
  }
  ctx.clearRect(0, 0, width, height);
  ctx.fillStyle = '#92a99d';
  ctx.fillRect(pad, pad, game.columns * cell, game.rows * cell);
  const now = view.time;
  for (let y = 0; y < game.rows; y++)
    for (let x = 0; x < game.columns; x++) {
      const px = pad + x * cell,
        py = pad + y * cell,
        index = y * game.columns + x,
        tile = game.tiles[index];
      roundRect(px + 1, py + 1, cell - 2, cell - 2, 4, (x + y) % 2 ? '#c7d3bf' : '#b7cbb0');
      if (tile === -1) {
        roundRect(px + 5, py + 8, cell - 10, cell - 12, 5, '#334759');
        roundRect(px + 5, py + 5, cell - 10, cell - 15, 5, '#4b6577');
        ctx.fillStyle = '#668293';
        ctx.fillRect(px + 10, py + 10, cell - 20, 3);
        ctx.fillStyle = '#344b5e';
        ctx.fillRect(px + 9, py + 30, cell - 18, 3);
        ctx.fillRect(px + 31, py + 11, 3, 20);
      } else if (tile > 0) {
        drawCoin(
          ctx,
          tile,
          px + cell / 2,
          py + cell / 2,
          now,
          index,
          game.coinAppearances?.[index],
        );
      }
      const item = game.items.indexOf(index);
      if (item >= 0) {
        roundRect(px + 11, py + 11, 42, 42, 10, '#285646');
        ctx.font = '28px sans-serif';
        ctx.textAlign = 'center';
        ctx.fillText(itemIcons[item], px + 32, py + 42);
      }
    }
  for (const player of game.players) {
    let x = player.position % game.columns,
      y = Math.floor(player.position / game.columns);
    const action = player.action;
    let progress = 0;
    if (action) {
      progress = Math.max(
        0,
        Math.min(1, (now - action.startedAt) / (action.endsAt - action.startedAt)),
      );
      if (action.type === 'move') {
        x += ((action.to % game.columns) - x) * progress;
        y += (Math.floor(action.to / game.columns) - y) * progress;
      }
      if (action.type === 'jump' && progress > 0.5) {
        x = action.to % game.columns;
        y = Math.floor(action.to / game.columns);
      }
    }
    const px = pad + x * cell + cell / 2,
      py = pad + y * cell + cell / 2;
    ctx.save();
    ctx.translate(px, py);
    if (action?.type === 'jump') {
      const scale = 0.5 + Math.abs(progress - 0.5);
      ctx.scale(scale, scale);
    }
    if (['confused', 'penalty', 'jump-failed'].includes(action?.type))
      ctx.rotate(Math.sin(progress * Math.PI * 3) * 0.12);
    if (player.effect?.type === 0 && action?.type === 'move') {
      ctx.globalAlpha = 0.18;
      const trailX = Math.sign((action.to % game.columns) - (action.from % game.columns)) * -14;
      const trailY =
        Math.sign(Math.floor(action.to / game.columns) - Math.floor(action.from / game.columns)) *
        -14;
      drawDirectionalCharacter(ctx, player.characterId, trailX, 27 + trailY, 72, player.facing, 1);
      ctx.globalAlpha = 1;
    }
    ctx.fillStyle = '#00000055';
    ctx.beginPath();
    ctx.ellipse(0, 19, 20, 8, 0, 0, Math.PI * 2);
    ctx.fill();
    ctx.strokeStyle = colors[player.id];
    ctx.lineWidth = 2;
    ctx.beginPath();
    ctx.ellipse(0, 21, 21, 7, 0, 0, Math.PI * 2);
    ctx.stroke();
    const walking = action?.type === 'move';
    const bob = walking
      ? -Math.sin(progress * Math.PI) * 1.5
      : Math.sin(now / 350 + player.id) * 0.7;
    drawDirectionalCharacter(
      ctx,
      player.characterId,
      0,
      27 + bob,
      72,
      player.facing,
      walking && progress > 0.15 && progress < 0.8 ? 1 : 0,
      player.effect?.type === 1,
    );
    ctx.textAlign = 'center';
    ctx.font = 'bold 11px monospace';
    ctx.fillStyle = colors[player.id];
    ctx.strokeStyle = '#172331';
    ctx.lineWidth = 3;
    ctx.strokeText(`P${player.id + 1}`, 0, 34);
    ctx.fillText(`P${player.id + 1}`, 0, 34);
    if (player.effect) {
      ctx.font = '22px sans-serif';
      ctx.fillText(itemIcons[player.effect.type], 0, -42);
    }
    if (action?.type === 'break') {
      ctx.font = '24px sans-serif';
      const [hammerX, hammerY] = [
        [-23, 0],
        [0, -30],
        [23, 0],
        [0, 15],
      ][player.facing ?? 3];
      ctx.fillText('🔨', hammerX, hammerY + Math.sin(progress * 10) * 8);
    }
    if (['confused', 'penalty'].includes(action?.type)) {
      ctx.font = 'bold 25px monospace';
      ctx.fillStyle = '#fff';
      ctx.strokeStyle = '#172331';
      ctx.lineWidth = 3;
      ctx.strokeText('?', 24, -20);
      ctx.fillText('?', 24, -20);
    }
    if (action?.type === 'jump-failed') {
      ctx.font = '20px sans-serif';
      ctx.fillText('✧', 20 + progress * 15, -30 + progress * 12);
    }
    ctx.restore();
  }
  for (const player of game.players) drawCoinPickup(ctx, player, now, game.columns, cell, pad);
}

async function initializeLanguages() {
  try {
    languageCapabilities = await api('/api/languages');
  } catch {
    languageCapabilities = DEFAULT_CAPABILITIES;
  }
  refreshLanguageUi();
  controls();
}

async function initializeAccount() {
  try {
    const session = testMode ? await api('/api/session') : await accountBar();
    loggedIn = Boolean(session?.user);
    refreshLanguageUi();
    if (session?.user && !testMode) {
      const duelOption = $('match-mode').querySelector('option[value="duel"]');
      duelOption.hidden = false;
      duelOption.disabled = false;
      void languageSettingsReady.then(() => {
        if (!languageCapabilities.registeredOpponents) return;
        const publicOption = $('match-mode').querySelector('option[value="public-duel"]');
        publicOption.hidden = false;
        publicOption.disabled = false;
      });
      let historyRequest = 0;
      const updateHistory = async () => {
        const request = ++historyRequest;
        const [entries] = await Promise.all([
          loadAccountList('/api/history', 'history', { cursor: true }),
          languageSettingsReady,
        ]);
        if (request !== historyRequest) return;
        history = entries;
        const selected = historyId;
        $('history-select').replaceChildren(new Option('경기 기록을 선택하세요', ''));
        for (const entry of history) {
          const playedAt = new Date(entry.playedAt).toLocaleString('ko-KR');
          const option = new Option(
            `${playedAt} · ${entry.mapName} · ${entry.algorithmName} · ${algorithmLanguage(entry.language).name} · ${entry.score}점`,
            entry.id,
          );
          const reason = unavailableLanguage(
            languageCapabilities,
            entry.language || 'javascript',
            loggedIn,
          );
          option.disabled = Boolean(reason);
          option.title = reason;
          $('history-select').add(option);
        }
        $('history-select').value = history.some(
          (entry) =>
            entry.id === selected &&
            !unavailableLanguage(languageCapabilities, entry.language || 'javascript', loggedIn),
        )
          ? selected
          : '';
        historyId = $('history-select').value;
        controls();
      };
      refreshHistory = updateHistory;
      $('history-refresh').addEventListener('click', () =>
        updateHistory().catch((error) => setError(error.message)),
      );
      const savedSelect = $('saved-current');
      const savedDialog = $('saved-code-dialog');
      let libraryRequest = 0;
      const unavailableCode = '선택한 저장 알고리즘을 사용할 수 없습니다. 다른 코드를 선택하세요.';
      const libraryError = (error) =>
        savedDialog.open ? savedCodeStatus(error.message, true) : setError(error.message);

      async function readSavedCode(id, signal) {
        const response = await fetch(`/api/algorithms/${id}/source`, { signal });
        if (response.status === 404) return null;
        if (!response.ok) throw new Error('저장된 코드를 불러오지 못했습니다.');
        const encoded = response.headers.get('X-Coinhunter-Metadata');
        if (!encoded) throw new Error('저장된 코드 정보를 불러오지 못했습니다.');
        const item = JSON.parse(decodeURIComponent(encoded));
        if (item.id !== id || !Number.isInteger(item.revision) || item.revision < 1)
          throw new Error('저장된 코드의 리비전을 확인할 수 없습니다.');
        const language = algorithmLanguage(item.language);
        const reason = unavailableLanguage(languageCapabilities, language.id, loggedIn);
        if (reason) throw new Error(reason);
        return {
          text: await response.text(),
          name: item.name + language.extension,
          language: language.id,
          algorithm: { id, revision: item.revision },
        };
      }

      refreshLibrary = async () => {
        const request = ++libraryRequest;
        refreshingLibrary = true;
        controls();
        try {
          const [algorithms] = await Promise.all([
            loadAccountList('/api/algorithms', 'algorithms'),
            languageSettingsReady,
          ]);
          const selectedId = savedSelect.value;
          if (request !== libraryRequest) return;
          savedSelect.replaceChildren(
            new Option(algorithms.length ? '코드를 선택하세요' : '저장된 코드가 없습니다', ''),
          );
          for (const item of algorithms) {
            const language = algorithmLanguage(item.language);
            const reason = unavailableLanguage(languageCapabilities, language.id, loggedIn);
            const option = new Option(`${item.name} · ${language.name}`, item.id);
            option.disabled = Boolean(reason);
            option.title = reason;
            savedSelect.add(option);
          }
          const options = [...savedSelect.options];
          savedSelect.value = options.some(
            (option) => option.value === selectedId && !option.disabled,
          )
            ? selectedId
            : '';

          const current = savedAlgorithm;
          if (!current || busy || active()) return;
          const latest = algorithms.find((item) => item.id === current.id);
          const option = options.find((item) => item.value === current.id);
          if (option && !option.disabled && latest.revision === current.revision) return;
          const updated = option && !option.disabled ? await readSavedCode(current.id) : null;
          if (request !== libraryRequest || savedAlgorithm !== current || busy || active()) return;
          if (updated) {
            useCode(updated);
            return;
          }
          if (savedSelect.value === current.id) savedSelect.value = '';
          option?.remove();
          clearSelectedCode();
          const message = option?.title || unavailableCode;
          fileValidation(message, true);
          if (savedDialog.open) savedCodeStatus(message, true);
        } finally {
          if (request === libraryRequest) {
            refreshingLibrary = false;
            controls();
          }
        }
      };

      $('choose-saved-code').addEventListener('click', () => {
        savedSelect.value = savedAlgorithm?.id ?? '';
        if (savedSelect.selectedIndex < 0) savedSelect.selectedIndex = 0;
        savedCodeStatus();
        savedDialog.showModal();
        void refreshLibrary().catch(libraryError);
      });
      $('close-saved-code').addEventListener('click', () => savedDialog.close());
      savedDialog.addEventListener('close', () => {
        savedCodeRequest?.abort();
        savedCodeRequest = null;
        controls();
      });
      $('refresh-library').addEventListener('click', () => {
        savedCodeStatus();
        void refreshLibrary().catch(libraryError);
      });
      savedSelect.addEventListener('change', () => {
        savedCodeStatus();
        controls();
      });
      $('saved-code-form').addEventListener('submit', async (event) => {
        event.preventDefault();
        if (!savedDialog.open || $('submit-saved-code').disabled) return;
        const selectedId = savedSelect.value;
        const controller = new AbortController();
        savedCodeRequest = controller;
        savedCodeStatus('코드를 불러오고 있습니다…');
        controls();
        try {
          const code = await readSavedCode(selectedId, controller.signal);
          if (controller.signal.aborted || !savedDialog.open) return;
          if (!code) {
            savedSelect.selectedOptions[0]?.remove();
            savedSelect.value = '';
            if (savedAlgorithm?.id === selectedId) {
              clearSelectedCode();
              fileValidation(unavailableCode, true);
            }
            savedCodeStatus(unavailableCode, true);
            return;
          }
          selectCodeInput('saved');
          useCode(code);
          savedDialog.close();
        } catch (error) {
          if (!controller.signal.aborted && savedDialog.open) savedCodeStatus(error.message, true);
        } finally {
          if (savedCodeRequest === controller) {
            savedCodeRequest = null;
            controls();
          }
        }
      });
      $('choose-saved-code').hidden = false;
      void updateHistory()
        .then(() => {
          if (!requestedOpponent || busy || active()) return;
          const options = [...$('history-select').options];
          if (options.some((option) => option.value === requestedOpponent && !option.disabled)) {
            $('match-mode').value = 'duel';
            $('match-mode').dispatchEvent(new Event('change'));
            $('history-select').value = requestedOpponent;
            $('history-select').dispatchEvent(new Event('change'));
          } else {
            setError('이전 경기의 알고리즘을 현재 설정에서 사용할 수 없습니다.');
          }
        })
        .catch((error) => setError(error.message));
    }
  } catch (error) {
    setError(error.message);
  } finally {
    $('code-source-options').removeAttribute('data-pending');
    controls();
  }
}
const languageSettingsReady = initializeLanguages();
void initializeAccount();
if (testMode) showSetupStep('position');

try {
  await Promise.all([loadCharacters(), loadCoins()]);
  for (const sample of document.querySelectorAll('.coin-sample'))
    drawCoinSample(sample.getContext('2d'), Number(sample.dataset.value));
  charactersReady = true;
  $('character-load-status').textContent = '';
  for (const card of document.querySelectorAll('.character-card')) {
    const portrait = card.querySelector('canvas');
    drawCharacter(portrait.getContext('2d'), card.querySelector('input').value, 90, 198, 200);
  }
  drawCharacter($('dummy-portrait').getContext('2d'), 'kobi', 40, 100, 100);
} catch {
  $('character-load-status').textContent = '게임 이미지를 불러오지 못했습니다. 새로고침해 주세요.';
}
try {
  const response = await fetch('/api/maps');
  const data = await response.json();
  maps = data.maps;
  for (const map of maps) {
    const option = document.createElement('option');
    option.value = map.id;
    option.textContent = map.name;
    $('map-select').append(option);
  }
  preview();
  const previous = sessionStorage.getItem(matchStorageKey);
  if (previous) {
    const result = await fetch(`/api/matches/${previous}`);
    if (result.ok) {
      matchId = previous;
      connect();
    } else sessionStorage.removeItem(matchStorageKey);
  }
} catch {
  setError('서버 연결을 확인한 후 새로고침하세요.');
}
renderBotSettings();
controls();
draw();

window.addEventListener('message', async (event) => {
  if (
    event.origin !== location.origin ||
    event.source !== window.parent ||
    window.parent === window ||
    event.data?.type !== 'editor-prepare'
  )
    return;
  const feedback = (message) =>
    window.parent.postMessage({ type: 'editor-feedback', message }, location.origin);
  try {
    if (busy || active()) throw new Error('진행 중인 경기를 먼저 종료하세요.');
    if (!(await api('/api/session')).user) throw new Error('로그인이 필요합니다.');
    loggedIn = true;
    if (typeof event.data.source !== 'string') throw new Error('코드가 필요합니다.');
    events?.close();
    matchId = null;
    sessionStorage.removeItem(matchStorageKey);
    renderLogs([]);
    setupStep = 'file';
    preview();
    await languageSettingsReady;
    const language = algorithmLanguage(event.data.language || 'javascript');
    const reason = unavailableLanguage(languageCapabilities, language.id, loggedIn);
    if (reason) throw new Error(reason);
    await loadFile(new File([event.data.source], '편집 중 코드' + language.extension), {
      language: language.id,
    });
    if (!source) throw new Error('테스트 코드를 준비하지 못했습니다.');
    showSetupStep('settings');
    window.parent.postMessage(
      { type: 'editor-prepared', requestId: event.data.requestId },
      location.origin,
    );
    feedback('코드를 전달했습니다. 맵과 시작 위치를 선택한 뒤 테스트를 시작하세요.');
  } catch (error) {
    window.parent.postMessage(
      { type: 'editor-prepare-failed', requestId: event.data.requestId, message: error.message },
      location.origin,
    );
  }
});
if (window.parent !== window) {
  document.body.classList.add('embedded-game');
  window.parent.postMessage({ type: 'editor-ready' }, location.origin);
}
