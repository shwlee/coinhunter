import {
  api,
  accountBar,
  loadAccountList,
  redirectAdminAccess,
  requireAdminSession,
} from './account.js';

const $ = (id) => document.getElementById(id);
const eventId = location.pathname.split('/')[3];
const path = (id) => `/api/admin/tournaments/${id}`;
const rounds = [
  ['qualifier', '예선', 1],
  ['round16', '16강', 1],
  ['quarterfinal', '8강', 2],
  ['semifinal', '4강', 3],
  ['final', '결승', 3],
];
const statusNames = {
  scheduled: '모집 예정',
  recruiting: '모집 중',
  closed: '접수 마감',
  cancelled: '미개최',
  qualifying: '예선 진행',
  'bracket-ready': '대진 편성 대기',
  'bracket-confirmed': '본선 대진 확정',
  'main-running': '본선 진행',
  'main-review': '본선 관리자 확인 필요',
  completed: '대회 종료',
  reserved: '준비 대기',
  prepared: '준비 완료',
  running: '진행 중',
  'awaiting-records': '기록 확정 중',
  'test-finished': '종료',
  'needs-review': '관리자 확인 필요',
  waiting: '대기',
  'waiting-start': '시작 대기',
  regular: '정규 차전 진행',
  tiebreak: '결정전 대기/진행',
  'timing-missing': '판정 시간 기록 누락',
  accepted: '결과 확정',
  confirmed: '조 결과 확정',
  cancelling: '종료 확인 중',
  invalid: '무효',
};
let state,
  codes = [],
  creationId,
  busy = false,
  bannerImage = null,
  activeTest,
  pollTimer,
  frames = [],
  replayTimer,
  testRequest,
  reviewRequest,
  competition,
  bracketPreview,
  operationPage = 1,
  operationRequest,
  qualificationPage = 0,
  renameTarget;
const date = (value) => new Date(value).toLocaleString('ko-KR');
const local = (value) => {
  const d = new Date(value);
  return new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16);
};
const randomSeed = () => crypto.getRandomValues(new Uint32Array(1))[0];
function message(text, error = false) {
  $('feedback').textContent = text;
  $('feedback').classList.toggle('error', error);
}
function error(err) {
  message(err.message, true);
}
function node(tag, text, className) {
  const e = document.createElement(tag);
  if (text !== undefined) e.textContent = text;
  if (className) e.className = className;
  return e;
}
function anchor(text, href) {
  const e = node('a', text, 'event-button-link');
  e.href = href;
  return e;
}
function setSettings(summary) {
  $('settings-panel').hidden = false;
  $('name').value = summary.name || '';
  $('description').value = summary.description || '';
  $('opens').value = local(summary.opensAt);
  $('deadline').value = local(summary.submissionDeadline);
  $('starts').value = local(summary.startsAt);
  $('capacity').value = summary.capacity ?? '';
}
function refreshList() {
  return api('/api/admin/tournaments').then(({ tournaments, banner }) => {
    $('list-panel').hidden = false;
    $('banner-panel').hidden = false;
    $('event-list').replaceChildren();
    $('banner-event').replaceChildren(new Option('게시된 대회 선택', ''));
    for (const item of tournaments) {
      const e = item.summary;
      const card = node('article', undefined, 'event-card');
      card.append(
        node('span', item.published ? statusNames[e.status] : '미게시', 'event-chip'),
        node('h2', e.name),
        node('p', `제출 마감 ${date(e.submissionDeadline)} · ${e.participants}명`),
        anchor('대회 설정', `/admin/tournaments/${e.id}`),
      );
      $('event-list').append(card);
      if (item.published) $('banner-event').add(new Option(e.name, e.id));
    }
    if (!tournaments.length) $('event-list').append(node('p', '등록된 대회가 없습니다.'));
    if (banner) {
      $('banner-event').value = banner.tournamentId;
      $('banner-title').value = banner.title;
      bannerImage = banner.imageData;
      $('banner-preview').src = bannerImage || '/assets/tournament-banner.webp';
    }
  });
}
$('new-event').onclick = () => {
  creationId = crypto.randomUUID();
  const now = Date.now();
  setSettings({
    name: '',
    description: '',
    opensAt: now,
    submissionDeadline: now + 86400000,
    startsAt: now + 172800000,
  });
  $('name').focus();
};
$('settings-form').onsubmit = async (ev) => {
  ev.preventDefault();
  if (busy) return;
  busy = true;
  try {
    const input = {
      id: eventId || creationId,
      expectedRevision: state?.revision || 0,
      name: $('name').value,
      description: $('description').value,
      opensAt: new Date($('opens').value).toISOString(),
      submissionDeadline: new Date($('deadline').value).toISOString(),
      startsAt: new Date($('starts').value).toISOString(),
      capacity: $('capacity').value ? Number($('capacity').value) : null,
    };
    const result = await api(eventId ? `${path(eventId)}/settings` : '/api/admin/tournaments', {
      method: eventId ? 'PUT' : 'POST',
      body: JSON.stringify(input),
    });
    if (!eventId) location.assign(`/admin/tournaments/${result.summary.id}`);
    else {
      state = result;
      renderDetail();
      message('대회 설정을 저장했습니다.');
    }
  } catch (e) {
    error(e);
  } finally {
    busy = false;
  }
};
$('publish').onclick = async () => {
  if (busy) return;
  busy = true;
  try {
    state = await api(`${path(eventId)}/publication`, {
      method: 'PUT',
      body: JSON.stringify({ published: !state.published, expectedRevision: state.revision }),
    });
    renderDetail();
    message(state.published ? '대회를 게시했습니다.' : '대회를 비공개로 전환했습니다.');
  } catch (e) {
    error(e);
  } finally {
    busy = false;
  }
};
$('banner-file').onchange = () => {
  const file = $('banner-file').files[0];
  if (!file) return;
  const reader = new FileReader();
  reader.onload = () => {
    bannerImage = reader.result;
    $('banner-preview').src = bannerImage;
  };
  reader.readAsDataURL(file);
};
$('default-banner').onclick = () => {
  bannerImage = null;
  $('banner-file').value = '';
  $('banner-preview').src = '/assets/tournament-banner.webp';
};
$('banner-form').onsubmit = async (ev) => {
  ev.preventDefault();
  try {
    await api('/api/admin/tournaments/banner', {
      method: 'PUT',
      body: JSON.stringify({
        tournamentId: $('banner-event').value,
        title: $('banner-title').value,
        imageData: bannerImage,
      }),
    });
    message('홈 배너를 게시했습니다.');
  } catch (e) {
    error(e);
  }
};
$('hide-banner').onclick = async () => {
  try {
    await api('/api/admin/tournaments/banner', { method: 'DELETE' });
    message('홈 배너를 내렸습니다.');
  } catch (e) {
    error(e);
  }
};
const assignmentMapValue = (a) => `${a.mapId}:${a.revision}`;
const draftMapValue = (map) => `${map.id}:${map.draftRevision}`;
function mapOptions(select, assignments = [], selected = select.value) {
  select.replaceChildren(new Option('맵 선택', ''));
  for (const m of state.maps)
    select.add(new Option(`${m.name} · v${m.draftRevision}`, draftMapValue(m)));
  for (const assigned of assignments) {
    const value = assignmentMapValue(assigned);
    if (![...select.options].some((option) => option.value === value)) {
      const name = state.maps.find((m) => m.id === assigned.mapId)?.name || '기존 맵';
      select.add(new Option(`${name} · 배정 v${assigned.revision}`, value));
    }
  }
  if ([...select.options].some((option) => option.value === selected)) select.value = selected;
}
function scheduleRow(round, kind, leg, assigned) {
  const tr = node('tr');
  tr.dataset.round = round;
  tr.dataset.kind = kind;
  tr.dataset.leg = leg;
  const roundLabel = rounds.find((r) => r[0] === round)?.[1];
  const rcell = node('td');
  if (kind === 'tiebreak') {
    const select = node('select');
    for (const r of rounds.slice(1)) select.add(new Option(r[1], r[0]));
    select.value = round;
    select.onchange = () => {
      tr.dataset.round = select.value;
    };
    rcell.append(select);
  } else rcell.textContent = roundLabel;
  const mapSelect = node('select');
  mapSelect.className = 'assigned-map';
  if (assigned) {
    mapSelect.dataset.assignedMap = assignmentMapValue(assigned);
    mapOptions(mapSelect, [assigned], mapSelect.dataset.assignedMap);
  } else mapOptions(mapSelect);
  const mapCell = node('td');
  mapCell.append(mapSelect);
  const flag = (className, checked) => {
    const cell = node('td'),
      input = node('input');
    input.type = 'checkbox';
    input.className = className;
    input.checked = !!checked;
    input.setAttribute('aria-label', className === 'black' ? '블랙매터' : '벽 파괴');
    cell.append(input);
    return cell;
  };
  const seedCell = node('td'),
    seed = node('input');
  seed.type = 'number';
  seed.min = '0';
  seed.max = '4294967295';
  seed.required = true;
  seed.className = 'seed';
  seed.value = assigned?.seed ?? randomSeed();
  seedCell.append(seed);
  const remove = node('td');
  if (kind === 'tiebreak') {
    const button = node('button', '삭제', 'secondary');
    button.type = 'button';
    button.onclick = () => tr.remove();
    remove.append(button);
  }
  tr.append(
    rcell,
    node('td', kind === 'tiebreak' ? '결정전' : kind === 'qualifier' ? '단판' : `${leg}차전`),
    mapCell,
    flag('black', assigned?.blackMatter),
    flag('walls', assigned?.destroyWalls),
    seedCell,
    remove,
  );
  $('schedule-rows').append(tr);
}
function renderSchedule() {
  $('schedule-rows').replaceChildren();
  for (const [round, , count] of rounds)
    for (let leg = 1; leg <= count; leg++) {
      const kind = round === 'qualifier' ? 'qualifier' : 'regular';
      scheduleRow(
        round,
        kind,
        leg,
        state.assignments.find((a) => a.round === round && a.kind === kind && a.leg === leg),
      );
    }
  for (const a of state.assignments.filter((a) => a.kind === 'tiebreak'))
    scheduleRow(a.round, a.kind, a.leg, a);
}
$('add-tiebreak').onclick = () => scheduleRow('round16', 'tiebreak', 1, null);
$('schedule-form').onsubmit = async (ev) => {
  ev.preventDefault();
  const assignments = [],
    legs = new Map();
  for (const row of $('schedule-rows').rows) {
    const value = row.querySelector('.assigned-map').value;
    if (!value) continue;
    const [mapId, revision] = value.split(':');
    let leg = Number(row.dataset.leg);
    if (row.dataset.kind === 'tiebreak') {
      leg = (legs.get(row.dataset.round) || 0) + 1;
      legs.set(row.dataset.round, leg);
    }
    assignments.push({
      round: row.dataset.round,
      kind: row.dataset.kind,
      leg,
      mapId,
      revision: Number(revision),
      blackMatter: row.querySelector('.black').checked,
      destroyWalls: row.querySelector('.walls').checked,
      seed: Number(row.querySelector('.seed').value),
    });
  }
  try {
    state = await api(`${path(eventId)}/schedule`, {
      method: 'PUT',
      body: JSON.stringify({ expectedRevision: state.revision, assignments }),
    });
    renderDetail();
    message('차전별 맵 배정을 저장했습니다.');
  } catch (e) {
    error(e);
  }
};
function renderTests(tests = state.tests) {
  const current = $('test-history').value;
  $('test-history').replaceChildren(new Option('시험 경기 선택', ''));
  for (const t of tests)
    $('test-history').add(
      new Option(
        `${date(t.reservedAt)} · ${statusNames[t.state] || t.state} · ${t.mapId.slice(-8)} v${t.mapRevision}`,
        t.executionId,
      ),
    );
  if (tests.some((t) => t.executionId === current)) $('test-history').value = current;
}
function renderPrivateMaps() {
  const list = $('private-maps');
  list.replaceChildren();
  for (const map of state.maps) {
    const card = node('div', undefined, 'event-card');
    const actions = node('div', undefined, 'event-actions');
    const rename = node('button', '이름 변경', 'secondary');
    rename.type = 'button';
    rename.dataset.renameMap = map.id;
    rename.setAttribute('aria-label', `${map.name} 이름 변경`);
    rename.hidden = (competition ?? state.competition).settingsLocked;
    rename.onclick = () => {
      if (busy) return;
      renameTarget = map;
      $('rename-map-name').value = map.name;
      renameError('');
      $('rename-map-dialog').showModal();
      $('rename-map-name').select();
    };
    actions.append(
      anchor(
        '편집',
        `/admin/tournaments/${eventId}/maps/editor?mapId=${encodeURIComponent(map.id)}`,
      ),
      rename,
    );
    card.append(
      node('h2', map.name),
      node('p', `${map.columns} × ${map.rows} · v${map.draftRevision}`),
      actions,
    );
    list.append(card);
  }
  if (!state.maps.length) list.append(node('p', '저장된 전용 맵이 없습니다.'));
}
function renameError(message) {
  const status = $('rename-map-error');
  status.textContent = message;
  status.hidden = !message;
}
$('cancel-map-rename').onclick = () => $('rename-map-dialog').close();
$('rename-map-dialog').addEventListener('cancel', (event) => {
  if (busy) event.preventDefault();
});
$('rename-map-dialog').addEventListener('close', () => {
  renameTarget = null;
});
$('rename-map-form').onsubmit = async (event) => {
  event.preventDefault();
  if (busy || !renameTarget) return;
  const name = $('rename-map-name').value.trim();
  if (!name) {
    renameError('맵 이름을 입력하세요.');
    $('rename-map-name').focus();
    return;
  }
  const previous = renameTarget;
  busy = true;
  renameError('');
  for (const control of event.currentTarget.elements) control.disabled = true;
  try {
    const result = await api(`${path(eventId)}/maps/${encodeURIComponent(previous.id)}/name`, {
      method: 'PUT',
      body: JSON.stringify({ name, expectedRevision: previous.draftRevision }),
    });
    if (state.revision === result.previousEventRevision) state.revision = result.revision;
    const renamed = result.map;
    state.maps = state.maps.map((map) =>
      map.id === renamed.id && map.draftRevision <= renamed.draftRevision ? renamed : map,
    );
    // Keep unsaved schedule fields and the versions already pinned to saved assignments.
    for (const select of document.querySelectorAll('#schedule-rows .assigned-map, #test-map')) {
      const assignments =
        select.id === 'test-map'
          ? state.assignments
          : state.assignments.filter((a) => assignmentMapValue(a) === select.dataset.assignedMap);
      const selection = select.value;
      const wasUnassignedDraft =
        selection === draftMapValue(previous) &&
        !assignments.some((a) => assignmentMapValue(a) === selection);
      mapOptions(select, assignments, wasUnassignedDraft ? draftMapValue(renamed) : selection);
    }
    $('rename-map-dialog').close();
    renderPrivateMaps();
    document.querySelector(`[data-rename-map="${CSS.escape(renamed.id)}"]`)?.focus();
    message('맵 이름을 저장했습니다.');
    void refreshCompetition().catch(error);
  } catch (e) {
    renameError(e.message);
  } finally {
    busy = false;
    for (const control of $('rename-map-form').elements) control.disabled = false;
  }
};
function renderDetail() {
  $('page-title').textContent = state.summary.name;
  $('back-link').href = '/admin/tournaments';
  $('back-link').textContent = '← 대회 목록';
  setSettings(state.summary);
  $('publish').hidden = false;
  $('publish').textContent = state.published ? '대회 비공개' : '대회 게시';
  $('public-link').hidden = !state.published;
  $('public-link').href = `/events/${eventId}`;
  for (const id of ['maps-panel', 'schedule-panel', 'participants-panel', 'test-panel'])
    $(id).hidden = false;
  $('new-map').href = `/admin/tournaments/${eventId}/maps/editor`;
  renderPrivateMaps();
  renderSchedule();
  $('participants').replaceChildren();
  for (const p of state.participants) {
    const tr = node('tr');
    const s = p.submission;
    for (const v of [
      p.nickname,
      s?.name || '—',
      s?.language === 'csharp' ? 'C#' : 'JS',
      s?.revision || '—',
      s?.submissionOrder || '—',
      s?.confirmed ? '확정' : '제출됨',
    ])
      tr.append(node('td', String(v)));
    $('participants').append(tr);
  }
  $('participant-count').textContent = `${state.participants.length}명`;
  $('participant-help').textContent = state.closedAt
    ? state.participants.length < 8
      ? '8명 미만으로 미개최 처리됩니다.'
      : '접수 마감 · 출전본 확정'
    : '마감 시 제출된 출전본이 확정됩니다.';
  mapOptions($('test-map'), state.assignments);
  const code = $('test-code').value;
  $('test-code').replaceChildren(new Option('코드 선택', ''));
  for (const c of codes) $('test-code').add(new Option(`${c.name} · v${c.revision}`, c.id));
  if (codes.some((c) => c.id === code)) $('test-code').value = code;
  if (!$('test-seed').value) $('test-seed').value = randomSeed();
  renderTests();
  renderCompetition(state.competition);
  const locked = state.competition.settingsLocked;
  for (const input of $('settings-form').querySelectorAll('input, textarea, button[type=submit]'))
    input.disabled = locked;
  for (const input of $('schedule-form').querySelectorAll('input, select, button'))
    input.disabled = locked;
  $('new-map').hidden = locked;
}

const roundLabel = (kind) => rounds.find(([key]) => key === kind)?.[1] || kind;
const mainReason = (reason) =>
  ({
    'timing-incomplete': '유효 호출시간 기록 누락',
    'frozen-source-unavailable': '확정 출전 코드 읽기 실패',
    'execution-admission-rejected': '실행 호스트에서 경기 준비 거부',
    'resource-waiting': '실행 자원 대기',
    'tournament-priority': '공식 경기 우선 실행으로 종료',
    'test-cancelled': '관리자 시험 경기 취소',
    'user-stopped': '사용자 요청으로 종료',
    'qualification-correction': '예선 정정에 따른 본선 재편성',
    'result-review': '공식 판정 확인 대기',
    'server-shutdown': '서버 종료로 경기 중단',
    'recording-unrecoverable': '경기 기록 복구 실패',
    'resource-cleanup-unconfirmed': '이전 실행 종료 확인 필요',
    'score-record-unrecoverable': '경기 점수 기록 복구 실패',
    'administrator-retry': '관리자가 재실행 요청',
    'timing-replay': '판정에 필요한 호출시간 재계측',
    'score-correction': '점수 정정',
    'timing-correction': '호출시간 정정',
    ignored: '미채택',
    duplicate: '이전과 동일한 통지',
  })[reason] || reason;

function operationName(attempt) {
  if (!attempt) return '—';
  const leg = attempt.kind === 'tiebreak' ? '결정전' : `${attempt.leg}차전`;
  return `${roundLabel(attempt.round)} ${attempt.order}조 · ${leg}${attempt.entrant ? ` · ${attempt.entrant}` : ''}`;
}

const recoveryNames = {
  'connection-retry': '연결 재시도',
  reconnected: '연결 복구',
  fencing: '실행 종료 확인',
  review: '관리자 확인',
  'finalization-retry': '종료 정리 재시도',
  'finalization-recovered': '종료 정리 완료',
  invalidated: '시도 무효',
  replacement: '대체 실행',
  'result-adopted': '결과 채택',
  'result-conflict': '결과 변경 확인',
  'result-notice': '결과 통지 처리',
  'termination-recheck': '종료 재확인 요청',
  'qualification-fence': '예선 정정에 따른 실행 종료',
};

async function refreshOperations() {
  if (!$('operation-panel').open || !eventId) return;
  operationRequest?.abort();
  const controller = new AbortController();
  operationRequest = controller;
  const section = $('operation-section').value;
  try {
    const query = new URLSearchParams({
      section,
      state: $('operation-filter').value,
      page: String(operationPage),
    });
    const data = await api(`${path(eventId)}/operations?${query}`, { signal: controller.signal });
    if (operationRequest !== controller) return;
    const s = data.summary;
    $('operation-summary').textContent =
      `대기 ${s.queued} · 자원 대기 ${s.resourceWaiting} · 준비 ${s.prepared} · 실행 ${s.running} · 기록 확정 ${s.recording} · 종료 확인 ${s.fencing} · 재연결 ${s.reconnecting} · 관리자 확인 ${s.review} · 계측 누락 ${s.timingMissing} · 완료 ${s.finalized} · 정리 대기 ${s.cleanupPending}`;
    $('operation-last').textContent = s.lastCompleted
      ? `마지막 완료 · ${operationName(s.lastCompleted)} · ${date(s.lastCompleted.adoptedAt)}`
      : '완료된 공식 차전이 없습니다.';
    const pages = Math.max(1, Math.ceil(data.total / data.pageSize));
    if (operationPage > pages) {
      operationPage = pages;
      return refreshOperations();
    }
    $('operation-page').textContent = `${operationPage} / ${pages} · ${data.total}건`;
    $('operation-prev').disabled = operationPage <= 1;
    $('operation-next').disabled = operationPage >= pages;
    const columns =
      section === 'attempts'
        ? ['경기', '시도', '상태', '사유', '예약/다음 확인', '결과']
        : ['경기', '기록', '시각', '사유', '관리자', '이전/현재 실행'];
    const header = node('tr');
    for (const column of columns) header.append(node('th', column));
    $('operation-head').replaceChildren(header);
    $('operation-rows').replaceChildren();
    for (const item of data.items) {
      const tr = node('tr');
      const values =
        section === 'attempts'
          ? [
              operationName(item),
              item.number,
              `${statusNames[item.state] || item.state}${item.connectionRetryPending ? ' · 재연결 대기' : ''}`,
              [
                mainReason(item.reviewReason || item.reason),
                ...(item.initializationFailures || []).map(
                  (p) => `${p.nickname} · 초기화 실패 (${p.reason})`,
                ),
              ]
                .filter(Boolean)
                .join(' / ') || '—',
              `${date(item.reservedAt)}${item.retryAfter ? ` / ${date(item.retryAfter)}` : ''}`,
              item.resultVersion == null
                ? '—'
                : `v${item.resultVersion} · 계측 누락 ${item.timingMissing ?? 0}명`,
            ]
          : [
              operationName(item.attempt),
              `${recoveryNames[item.kind] || item.kind}${item.resultVersion != null ? ` v${item.resultVersion}` : ''}`,
              date(item.at),
              mainReason(item.reason) || '—',
              item.administratorId || '—',
              `${item.previousExecutionId ? `${item.previousExecutionId} → ` : ''}${item.attempt?.executionId || '—'}`,
            ];
      for (const value of values) tr.append(node('td', String(value)));
      if (
        section === 'attempts' &&
        item.state === 'accepted' &&
        item.resultVersion != null &&
        state?.published
      )
        tr.lastElementChild.append(
          document.createElement('br'),
          anchor('관전/기록', `/events/${eventId}/games/${item.executionId}`),
        );
      if (section === 'attempts' && item.canRecheck) {
        const recheck = node('button', '종료 재확인', 'secondary');
        recheck.type = 'button';
        let requestId;
        recheck.onclick = async () => {
          recheck.disabled = true;
          try {
            requestId ||= crypto.randomUUID();
            await api(`${path(eventId)}/operations/recheck`, {
              method: 'POST',
              body: JSON.stringify({ executionId: item.executionId, requestId }),
            });
            await refreshCompetition(true);
          } catch (e) {
            error(e);
            recheck.disabled = false;
          }
        };
        tr.lastElementChild.append(document.createElement('br'), recheck);
      }
      $('operation-rows').append(tr);
    }
  } catch (e) {
    if (e.name !== 'AbortError' && operationRequest === controller) error(e);
  }
}
$('operation-panel').ontoggle = () => {
  if ($('operation-panel').open) void refreshOperations();
  else operationRequest?.abort();
};
$('operation-section').onchange = () => {
  $('operation-filter-label').hidden = $('operation-section').value === 'history';
  operationPage = 1;
  void refreshOperations();
};
$('operation-filter').onchange = () => {
  operationPage = 1;
  void refreshOperations();
};
$('operation-refresh').onclick = () => refreshOperations();
$('operation-prev').onclick = () => {
  operationPage--;
  void refreshOperations();
};
$('operation-next').onclick = () => {
  operationPage++;
  void refreshOperations();
};
function renderQualificationRanking() {
  const rankings = competition?.qualification.rankings || [];
  $('qualification-ranking').hidden = !rankings.length;
  const pages = Math.max(1, Math.ceil(rankings.length / 10));
  qualificationPage = Math.min(qualificationPage, pages - 1);
  $('qualification-rows').replaceChildren();
  for (const row of rankings.slice(qualificationPage * 10, (qualificationPage + 1) * 10)) {
    const tr = node('tr');
    for (const value of [
      row.rank,
      row.nickname,
      row.initializationFailure
        ? `${row.score} · 초기화 실패 (${row.initializationFailure})`
        : row.score,
      row.selected ? '본선 진출' : '탈락',
      row.timingNs == null ? '—' : `${(row.timingNs / 1000000).toFixed(6)} ms`,
      row.submissionOrder ?? '—',
    ])
      tr.append(node('td', String(value)));
    $('qualification-rows').append(tr);
  }
  $('qualification-page').textContent = `${qualificationPage + 1} / ${pages}`;
  $('qualification-prev').disabled = qualificationPage === 0;
  $('qualification-next').disabled = qualificationPage + 1 >= pages;
}
function renderMainProgress(card, progress) {
  card.append(
    node('span', statusNames[progress.state] || progress.state, 'event-chip'),
    node('p', `정규 차전 ${progress.regularCompleted}/${progress.regularTotal}`),
  );
  const basis = {
    score: '정규 점수',
    'tiebreak-score': '결정전 점수',
    'tiebreak-time': '결정전 호출시간 합',
    'submission-order': '출전본 접수 순번',
    'initialization-failure': '초기화 성공 여부',
  };
  if (progress.decision)
    card.append(node('p', `판정 기준 · ${basis[progress.decision.basis]}`, 'event-muted'));
  if (progress.rankings.length) {
    const list = node('ul');
    for (const rank of progress.rankings) {
      const fields = [`${rank.rank}위 ${rank.nickname} · ${rank.score}점`];
      if (rank.tiebreakScore != null) fields.push(`결정전 ${rank.tiebreakScore}점`);
      if (rank.timingNs != null) fields.push(`${(rank.timingNs / 1000000).toFixed(6)} ms`);
      if (rank.submissionOrder != null) fields.push(`접수 ${rank.submissionOrder}번`);
      if (progress.decision && progress.round !== 'final' && rank.rank <= progress.advanceCount)
        fields.push('진출');
      if (progress.decision && progress.round === 'final')
        fields.push(rank.rank === 1 ? '우승' : '준우승');
      list.append(node('li', fields.join(' · ')));
    }
    card.append(list);
  }
  for (const fixture of progress.fixtures) {
    const line = node('div', undefined, 'event-actions');
    const leg = fixture.kind === 'tiebreak' ? '결정전' : `${fixture.leg}차전`;
    line.append(node('span', `${leg} · ${statusNames[fixture.state] || fixture.state}`));
    if (fixture.attempts > 1)
      line.append(node('span', `실행 ${fixture.attempts}회`, 'event-muted'));
    if (fixture.canRetry) {
      const button = node('button', '재실행', 'secondary');
      button.type = 'button';
      let requestId;
      button.onclick = async () => {
        if (!confirm(`${leg}의 기존 시도를 무효 처리하고 재실행하시겠습니까?`)) return;
        button.disabled = true;
        try {
          requestId ||= crypto.randomUUID();
          await api(`${path(eventId)}/main/retry`, {
            method: 'POST',
            body: JSON.stringify({ executionId: fixture.executionId, requestId }),
          });
          await refreshCompetition();
        } catch (e) {
          error(e);
          button.disabled = false;
        }
      };
      line.append(button);
    }
    card.append(line);
    if (fixture.reason && fixture.state !== 'accepted')
      card.append(node('p', mainReason(fixture.reason), 'event-muted'));
    if (fixture.players?.length) {
      const list = node('ul');
      for (const player of [...fixture.players].sort((a, b) => b.score - a.score))
        list.append(
          node(
            'li',
            `${player.name}${player.bot ? ' (봇)' : ''} · ${player.score}점${player.initializationFailure ? ` · 초기화 실패 (${player.initializationFailure})` : ''}`,
          ),
        );
      card.append(list);
    }
  }
}
function renderBracket(groups, progress = []) {
  $('bracket-groups').replaceChildren();
  for (const group of groups || []) {
    const card = node('article', undefined, 'event-card');
    card.append(
      node('h3', `${roundLabel(group.round)} · ${group.order}조`),
      node(
        'p',
        `${group.slots.filter((s) => !s.bot).length}명 · 봇 ${group.slots.filter((s) => s.bot).length} · ${group.round === 'final' ? '결승' : `${group.advanceCount}명 진출`}`,
        'event-muted',
      ),
    );
    const list = node('ol', undefined, 'bracket-slots');
    for (const slot of group.slots) {
      const name =
        slot.nickname ||
        slot.bot ||
        `${roundLabel(slot.from.round)} ${slot.from.order}조 ${slot.fromRank}위`;
      list.append(node('li', `시작 위치 ${slot.startSlot + 1} · ${name}`));
    }
    card.append(list);
    const groupProgress = progress.find((item) => item.groupId === group.id);
    if (groupProgress) renderMainProgress(card, groupProgress);
    $('bracket-groups').append(card);
  }
}
function renderCompetition(value) {
  if (competition && value.expectedRevision < competition.expectedRevision) return;
  competition = value;
  for (const button of $('private-maps').querySelectorAll('[data-rename-map]'))
    button.hidden = value.settingsLocked;
  if (bracketPreview && bracketPreview.expectedRevision !== value.expectedRevision)
    bracketPreview = null;
  $('competition-panel').hidden = false;
  const q = value.qualification;
  const mapsComplete = value.requirements.every((r) => r.complete);
  $('competition-status').textContent = value.reviewRequired
    ? '공식 결과 변경으로 관리자 확인이 필요합니다.'
    : value.main.mainCompletedAt
      ? '결승 결과가 확정되어 대회가 종료되었습니다.'
      : value.confirmation
        ? '본선 대진이 확정되었습니다. 각 조의 진행 현황과 결과를 확인할 수 있습니다.'
        : value.readyForBracket
          ? '본선 대진을 편성할 수 있습니다.'
          : q.total
            ? '예선은 접수 마감 및 대회 시작 시각 이후 필요한 맵이 모두 준비되면 자동으로 진행됩니다.'
            : '참가 접수 마감 후 대진을 편성할 수 있습니다.';
  $('main-conflicts').replaceChildren();
  $('main-conflicts').hidden = !value.reviewRequired;
  if (value.qualificationReviewRequired) {
    $('main-conflicts').append(node('p', '예선 진출 결과의 정정 여부를 확인하세요.'));
    for (const conflict of value.qualificationConflicts) {
      const players = conflict.players.map(
        (p) => `${p.nickname} · ${p.score}점 · ${p.timingNs ?? '미계측'} ns`,
      );
      $('main-conflicts').append(
        node(
          'p',
          `예선 결과 v${conflict.adoptedVersion} → v${conflict.offeredVersion} · ${players.join(', ')}`,
          'event-muted',
        ),
      );
    }
    const recovery = value.qualificationRecovery;
    if (recovery.added.length || recovery.removed.length)
      $('main-conflicts').append(
        node(
          'p',
          `진출 추가 ${recovery.added.join(', ') || '없음'} · 진출 제외 ${recovery.removed.join(', ') || '없음'}`,
        ),
      );
  }
  for (const conflict of value.main.conflicts) {
    const group = value.main.groups.find((item) => item.groupId === conflict.groupId);
    const reason =
      conflict.reason === 'score-correction' ? '확정 점수 정정' : '판정에 사용한 호출시간 정정';
    $('main-conflicts').append(
      node(
        'p',
        `${group ? `${roundLabel(group.round)} ${group.order}조` : '본선'} · ${reason} · 결과 v${conflict.adoptedVersion} → v${conflict.offeredVersion}`,
        'event-muted',
      ),
    );
    if (conflict.offered) {
      const players = conflict.offered.players.map((player) => {
        const nickname =
          group?.rankings.find((r) => r.entryId === player.entryId)?.nickname || '봇';
        return `${nickname} · ${player.score}점 · ${player.timing?.totalNs ?? '미계측'} ns`;
      });
      $('main-conflicts').append(node('p', players.join(', '), 'event-muted'));
    }
  }
  $('review-form').hidden = !value.reviewRequired;
  $('review-fence').hidden = !value.qualificationRecovery.canFence;
  $('review-rebuild').hidden = !value.qualificationRecovery.canRebuild;
  $('review-history').hidden = !value.reviewResolutions.length;
  const reviewNames = {
    'fence-main': '본선 실행 종료 요청',
    'rebuild-qualification': '예선 정정 및 재편성',
    'retain-confirmed': '기존 공식 판정 유지',
  };
  $('review-history-list').replaceChildren(
    ...value.reviewResolutions.map((r) =>
      node(
        'p',
        `${date(r.at)} · ${reviewNames[r.action] || r.action} · ${r.reason}`,
        'event-muted',
      ),
    ),
  );
  $('competition-maps').replaceChildren();
  for (const row of value.requirements) {
    const card = node('article', undefined, 'event-card');
    card.append(
      node('h3', roundLabel(row.round)),
      node(
        'p',
        `정규 맵 ${row.regularAssigned}/${row.regular} · 결정전 맵 ${row.tiebreakAssigned}/${row.tiebreak}`,
      ),
      node('span', row.complete ? '준비 완료' : '맵 배정 필요', 'event-chip'),
    );
    $('competition-maps').append(card);
  }
  $('qualification-panel').hidden = !q.total;
  $('qualification-progress').textContent =
    `${q.total}명 · 완료 ${q.completed} · 진행/준비 ${q.active} · 대기 ${q.waiting} · 관리자 확인 ${q.needsReview}`;
  $('qualification-retries').replaceChildren();
  for (const [people, label] of [
    [q.missingTiming, '진출선 호출시간 누락'],
    [q.retryableEntries, '복구 가능한 경기 오류'],
  ]) {
    for (const person of people) {
      const line = node('div', undefined, 'event-actions');
      line.append(node('span', `${person.nickname} · ${label}`));
      const button = node('button', '예선 재실행', 'secondary');
      button.type = 'button';
      let requestId;
      button.onclick = async () => {
        if (!confirm(`${person.nickname}님의 기존 예선 시도를 무효 처리하고 재실행하시겠습니까?`))
          return;
        button.disabled = true;
        try {
          requestId ||= crypto.randomUUID();
          await api(`${path(eventId)}/qualification/retry`, {
            method: 'POST',
            body: JSON.stringify({ entryId: person.entryId, requestId }),
          });
          await refreshCompetition();
        } catch (e) {
          error(e);
          button.disabled = false;
        }
      };
      line.append(button);
      $('qualification-retries').append(line);
    }
  }
  renderQualificationRanking();
  $('bracket-preview').hidden = !value.readyForBracket || !!value.confirmation;
  $('bracket-preview').textContent = bracketPreview ? '다시 편성' : '대진 미리보기';
  $('bracket-confirm').hidden = !bracketPreview || !!value.confirmation;
  $('bracket-confirm').disabled = !mapsComplete || busy;
  renderBracket(value.groups || bracketPreview?.groups, value.main.groups);
  void refreshOperations();
}
async function refreshCompetition(force = false) {
  const latest = await api(path(eventId));
  // Refresh progress independently of the settings and schedule edit baseline.
  if (force || latest.competition.expectedRevision !== competition?.expectedRevision)
    renderCompetition(latest.competition);
}
$('competition-refresh').onclick = () => refreshCompetition(true).catch(error);
$('review-form').onsubmit = async (event) => {
  event.preventDefault();
  if (busy) return;
  const action = event.submitter.value;
  const reason = $('review-reason').value.trim();
  if (
    !reason ||
    !confirm(
      action === 'retain-confirmed'
        ? '정정 제안과 기존 판정을 확인하고 기존 공식 판정을 유지하시겠습니까?'
        : action === 'fence-main'
          ? '미완료 본선 실행을 종료하시겠습니까?'
          : '정정된 예선 결과로 본선 대진을 재편성하시겠습니까?',
    )
  )
    return;
  busy = true;
  try {
    if (reviewRequest?.action !== action || reviewRequest?.reason !== reason)
      reviewRequest = { requestId: crypto.randomUUID(), action, reason };
    const result = await api(`${path(eventId)}/operations/resolve-review`, {
      method: 'POST',
      body: JSON.stringify({ ...reviewRequest, expectedRevision: competition.expectedRevision }),
    });
    reviewRequest = null;
    $('review-reason').value = '';
    renderCompetition(result.competition);
    message('판정 확인 요청을 처리했습니다.');
  } catch (e) {
    error(e);
    await refreshCompetition(true).catch(error);
  } finally {
    busy = false;
  }
};
$('qualification-prev').onclick = () => {
  qualificationPage--;
  renderQualificationRanking();
};
$('qualification-next').onclick = () => {
  qualificationPage++;
  renderQualificationRanking();
};
$('bracket-preview').onclick = async () => {
  try {
    bracketPreview = await api(`${path(eventId)}/bracket/preview?seed=${randomSeed()}`);
    const latest = await api(path(eventId));
    renderCompetition(latest.competition);
    if (!bracketPreview) message('대회 기록이 변경되었습니다. 다시 편성하세요.', true);
  } catch (e) {
    error(e);
  }
};
$('bracket-confirm').onclick = async () => {
  if (!bracketPreview || busy || !confirm('표시된 본선 대진을 확정하시겠습니까?')) return;
  busy = true;
  $('bracket-confirm').disabled = true;
  try {
    const { expectedRevision, seed } = bracketPreview;
    state = await api(`${path(eventId)}/bracket/confirm`, {
      method: 'POST',
      body: JSON.stringify({ expectedRevision, seed }),
    });
    bracketPreview = null;
    renderDetail();
    message('본선 대진을 확정했습니다.');
  } catch (e) {
    error(e);
  } finally {
    busy = false;
    if (competition) renderCompetition(competition);
  }
};
async function refreshDetail() {
  state = await api(path(eventId));
  renderDetail();
}
$('test-map').onchange = () => {
  const assigned = state.assignments.find(
    (a) => `${a.mapId}:${a.revision}` === $('test-map').value,
  );
  if (!assigned) return;
  $('test-black').checked = assigned.blackMatter;
  $('test-walls').checked = assigned.destroyWalls;
  $('test-seed').value = assigned.seed;
};
function drawGame(game) {
  if (!game?.tiles || !game?.players) return;
  const table = node('table'),
    body = node('tbody');
  for (let y = 0; y < game.rows; y++) {
    const row = node('tr');
    for (let x = 0; x < game.columns; x++) {
      const i = y * game.columns + x,
        tile = game.tiles[i],
        cell = node(
          'td',
          tile > 0 ? String(tile) : '',
          tile === -1 ? 'wall' : tile > 0 ? 'coin' : '',
        );
      for (const p of game.players.filter((p) => p.position === i)) {
        const mark = node('span', String(p.id + 1), 'test-player');
        mark.title = p.name;
        cell.append(mark);
      }
      row.append(cell);
    }
    body.append(row);
  }
  table.append(body);
  $('test-board').replaceChildren(table);
  $('test-scores').replaceChildren(
    ...game.players.map((p) => node('span', `${p.name} · ${p.score}점`)),
  );
}
async function pollTest() {
  if (!activeTest) return;
  const id = activeTest;
  try {
    const data = await api(`${path(eventId)}/tests/${id}`);
    if (activeTest !== id) return;
    $('test-status').textContent =
      `${statusNames[data.state] || data.state}${data.reason ? ` · ${mainReason(data.reason)}` : ''}`;
    drawGame(data.snapshot?.game || data.result?.snapshot?.game);
    const done = ['test-finished', 'needs-review', 'invalid', 'accepted'].includes(data.state);
    $('test-cancel').hidden = !data.canCancel;
    $('test-log').hidden = !done;
    $('test-log').href = `${path(eventId)}/tests/${id}/recording`;
    $('test-replay').hidden = !done;
    if (!done) pollTimer = setTimeout(pollTest, 500);
    else {
      const latest = await api(path(eventId));
      renderTests(latest.tests);
      $('test-history').value = id;
    }
  } catch (e) {
    error(e);
  }
}
function selectTest(id) {
  clearTimeout(pollTimer);
  pauseReplay();
  frames = [];
  activeTest = id;
  $('test-log').hidden = true;
  $('test-cancel').hidden = true;
  $('test-replay').hidden = true;
  $('test-timeline').hidden = true;
  $('test-play-pause').hidden = true;
  $('test-board').replaceChildren();
  $('test-scores').replaceChildren();
  $('test-status').textContent = '';
  if (id) void pollTest();
}
$('test-history').onchange = () => selectTest($('test-history').value);
$('test-cancel').onclick = async () => {
  const id = activeTest;
  if (!id || !confirm('선택한 시험 경기를 취소하시겠습니까?')) return;
  $('test-cancel').disabled = true;
  clearTimeout(pollTimer);
  try {
    await api(`${path(eventId)}/tests/${id}`, { method: 'DELETE' });
    if (activeTest === id) await pollTest();
  } catch (e) {
    error(e);
  } finally {
    $('test-cancel').disabled = false;
  }
};
$('test-refresh').onclick = async () => {
  try {
    const latest = await api(path(eventId));
    renderTests(latest.tests);
    if (activeTest) await pollTest();
  } catch (e) {
    error(e);
  }
};
$('test-form').onsubmit = async (ev) => {
  ev.preventDefault();
  if (busy) return;
  busy = true;
  try {
    const [mapId, rev] = $('test-map').value.split(':');
    const code = codes.find((c) => c.id === $('test-code').value);
    if (!code || !mapId) return;
    const input = {
      algorithmId: code.id,
      revision: code.revision,
      mapId,
      mapRevision: Number(rev),
      playerCount: Number($('test-count').value),
      startSlot: Number($('test-slot').value),
      characterId: $('test-character').value,
      blackMatter: $('test-black').checked,
      destroyWalls: $('test-walls').checked,
      seed: Number($('test-seed').value),
    };
    const signature = JSON.stringify(input);
    if (testRequest?.signature !== signature)
      testRequest = { signature, requestId: crypto.randomUUID() };
    const { executionId } = await api(`${path(eventId)}/tests`, {
      method: 'POST',
      body: JSON.stringify({ ...input, requestId: testRequest.requestId }),
    });
    testRequest = null;
    const latest = await api(path(eventId));
    renderTests(latest.tests);
    $('test-history').value = executionId;
    selectTest(executionId);
  } catch (e) {
    error(e);
  } finally {
    busy = false;
  }
};
$('test-replay').onclick = async () => {
  pauseReplay();
  const id = activeTest;
  try {
    const response = await fetch(`${path(eventId)}/tests/${id}/recording`);
    if (redirectAdminAccess(response.status)) return;
    if (!response.ok) throw new Error('시험 경기 기록을 불러올 수 없습니다.');
    const recorded = (await response.text())
      .split('\n')
      .filter(Boolean)
      .map((line) => {
        const record = JSON.parse(line);
        return { time: record.timeMs, game: record.payload?.game };
      })
      .filter((frame) => frame.game?.players && frame.game?.tiles);
    if (activeTest !== id) return;
    frames = recorded;
    if (!frames.length) throw new Error('재생할 보드 기록이 없습니다.');
    $('test-timeline').max = frames.length - 1;
    $('test-timeline').value = 0;
    $('test-timeline').hidden = false;
    $('test-play-pause').hidden = false;
    drawGame(frames[0].game);
    playReplay();
  } catch (e) {
    error(e);
  }
};
function pauseReplay() {
  clearTimeout(replayTimer);
  replayTimer = undefined;
  $('test-play-pause').textContent = '재생';
}
function playReplay() {
  if (frames.length < 2) return;
  const timeline = $('test-timeline');
  let index = Number(timeline.value);
  if (index >= frames.length - 1) {
    index = 0;
    timeline.value = '0';
    drawGame(frames[0].game);
  }
  $('test-play-pause').textContent = '일시 정지';
  function advance() {
    index++;
    timeline.value = index;
    drawGame(frames[index].game);
    if (index >= frames.length - 1) pauseReplay();
    else
      replayTimer = setTimeout(advance, Math.max(16, frames[index + 1].time - frames[index].time));
  }
  replayTimer = setTimeout(advance, Math.max(16, frames[index + 1].time - frames[index].time));
}
$('test-play-pause').onclick = () => (replayTimer === undefined ? playReplay() : pauseReplay());
$('test-timeline').oninput = () => {
  pauseReplay();
  if (frames.length) drawGame(frames[Number($('test-timeline').value)].game);
};
try {
  const session = await accountBar();
  if (requireAdminSession(session)) {
    if (eventId) {
      codes = (await loadAccountList('/api/algorithms', 'algorithms')).filter(
        (c) =>
          ['passed', 'warning'].includes(c.validation?.state) &&
          (c.language !== 'csharp' || c.validation?.executionAllowed),
      );
      await refreshDetail();
      setInterval(() => {
        if (
          !busy &&
          competition &&
          !competition.main.mainCompletedAt &&
          (competition.qualification.total || competition.confirmation)
        )
          void refreshCompetition().catch(error);
      }, 3000);
    } else await refreshList();
  }
} catch (e) {
  error(e);
}
