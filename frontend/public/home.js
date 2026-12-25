import { api, configureAdminLink, loadAccountList } from './account.js';
import { algorithmLanguage, DEFAULT_CAPABILITIES } from './algorithm-languages.js';
import { createAlgorithm, createNewAlgorithmDialog } from './new-algorithm-dialog.js';
import { drawCharacter, loadPortraits } from './character-renderer.js';
import { renderResultAnalysis } from './result-analysis.js';
import { CHARACTERS } from './shared/characters.js';

const $ = (id) => document.getElementById(id);
const listPageSize = 10;
const codeFilters = new Map(
  [...$('sidebar-codes').querySelectorAll('[data-language]')].map((anchor) => [
    anchor.dataset.language,
    anchor,
  ]),
);
const stores = {
  codes: {
    path: '/api/algorithms',
    key: 'algorithms',
    items: [],
    pending: true,
    request: 0,
    sort: { key: 'updatedAt', direction: 'descending' },
    paging: { filter: '', page: 1 },
  },
  history: {
    path: '/api/history',
    key: 'history',
    items: [],
    pending: true,
    request: 0,
    cursor: true,
    sort: { key: 'playedAt', direction: 'descending' },
    paging: { filter: '', page: 1 },
  },
};
const deleteDialog = $('delete-code-dialog');
const cancelCodeDelete = $('cancel-code-delete');
const confirmCodeDelete = $('confirm-code-delete');
const maps = new Map();
const thumbnails = new Map();
const shortDate = new Intl.DateTimeFormat('ko-KR', { month: '2-digit', day: '2-digit' });
const fullDate = new Intl.DateTimeFormat('ko-KR', { dateStyle: 'medium', timeStyle: 'short' });
const number = new Intl.NumberFormat('ko-KR');
const collator = new Intl.Collator('ko-KR', { numeric: true, sensitivity: 'base' });
const guidPattern = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i;
let user;
let detailRequest;
let deleteTarget;
let publicationsEnabled = false;
let publicationTarget;
const publicationDialog = $('publication-dialog');

function element(tag, className = '', text = '') {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text) node.textContent = text;
  return node;
}

function icon(name, className = '') {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  const use = document.createElementNS(svg.namespaceURI, 'use');
  svg.setAttribute('class', ('icon ' + className).trim());
  svg.setAttribute('aria-hidden', 'true');
  use.setAttribute('href', '#icon-' + name);
  svg.append(use);
  return svg;
}

function link(href, text, className = '', arrow = false) {
  const anchor = element('a', className, text);
  anchor.href = href;
  if (arrow) anchor.append(icon('chevron'));
  return anchor;
}

function newAlgorithmButton(className) {
  const button = element('button', className, '새 알고리즘');
  button.type = 'button';
  button.dataset.newAlgorithm = '';
  button.setAttribute('aria-haspopup', 'dialog');
  return button;
}

function date(value, formatter = shortDate) {
  const timestamp = new Date(value || '');
  return Number.isNaN(timestamp.getTime()) ? '—' : formatter.format(timestamp);
}

function codeHref(item) {
  return '/editor?algorithmId=' + encodeURIComponent(item.id);
}
function historyMapHref(mapKey) {
  return '#history/map/' + mapKey;
}
function matchHref(item, mapKey = '') {
  return (mapKey ? historyMapHref(mapKey) : '#history') + '/' + encodeURIComponent(item.id);
}
function mapName(item) {
  return item.mapName || '경기 기록';
}
function historyMapKey(item) {
  return item.mapId ? encodeURIComponent(item.mapId) : 'name:' + encodeURIComponent(mapName(item));
}
function score(item) {
  return number.format(item.score ?? 0) + '점';
}
function mode(item) {
  if (item.mode === 'public-duel') return '다른 사람과 대결';
  return item.mode === 'duel' ? '이전 알고리즘 대결' : '연습';
}
function language(item) {
  return algorithmLanguage(item.language || 'javascript').name;
}

const validationLabels = {
  passed: '검사 통과',
  warning: '검사 경고',
  failed: '검사 실패',
  pending: '검사 중',
  stale: '재검사 필요',
};
function validationLabel(item) {
  const state = item.validation?.state;
  return Object.hasOwn(validationLabels, state) ? validationLabels[state] : '검사 필요';
}
function statusChip(item) {
  const state = item.validation?.state;
  const className =
    state === 'passed' ? ' passed' : ['warning', 'failed'].includes(state) ? ' attention' : '';
  const chip = element('span', 'status-chip' + className);
  if (state === 'passed') chip.append(icon('check'));
  chip.append(validationLabel(item));
  return chip;
}

function thumbnail(item) {
  const map = maps.get(item.mapId);
  if (!map) return icon('history', 'entry-icon');
  if (!thumbnails.has(map.id)) {
    const canvas = document.createElement('canvas');
    canvas.width = 106;
    canvas.height = 76;
    const ctx = canvas.getContext('2d');
    const cell = Math.min(100 / map.columns, 70 / map.rows);
    const left = (106 - cell * map.columns) / 2;
    const top = (76 - cell * map.rows) / 2;
    map.tiles.forEach((tile, i) => {
      const col = i % map.columns;
      const row = Math.floor(i / map.columns);
      const x = left + col * cell;
      const y = top + row * cell;
      ctx.fillStyle = tile === -1 ? '#324b62' : (col + row) % 2 ? '#789178' : '#8ca688';
      ctx.fillRect(x, y, cell + 0.15, cell + 0.15);
      if (tile > 0) {
        ctx.fillStyle = tile >= 100 ? '#ffdf72' : '#e8a943';
        ctx.beginPath();
        ctx.arc(x + cell / 2, y + cell / 2, Math.max(0.6, cell * 0.26), 0, Math.PI * 2);
        ctx.fill();
      }
    });
    thumbnails.set(map.id, canvas.toDataURL());
  }
  const image = element('img', 'map-thumbnail');
  image.src = thumbnails.get(map.id);
  image.alt = '';
  return image;
}

function description(title, meta) {
  const content = element('span', 'entry-description');
  content.append(element('strong', '', title), element('small', '', meta));
  return content;
}

function notice(kind, filter = '') {
  const store = stores[kind];
  const isCodes = kind === 'codes';
  if (store.pending) return element('p', 'empty', '불러오는 중…');
  const wrapper = element('div', 'empty');
  if (store.error) {
    const retry = element('button', 'button', '다시 불러오기');
    retry.type = 'button';
    retry.onclick = () => void refresh(kind);
    wrapper.append(element('div', '', store.error), retry);
  } else {
    const message = isCodes
      ? filter
        ? `저장된 ${algorithmLanguage(filter).name} 코드가 없습니다.`
        : '저장된 알고리즘이 없습니다.'
      : filter
        ? '선택한 맵의 경기 기록이 없습니다.'
        : '완료한 경기 기록이 없습니다.';
    wrapper.append(element('div', '', message));
    if (isCodes) wrapper.append(newAlgorithmButton('button'));
    else if (!filter) wrapper.append(link('/game', '첫 경기 시작', 'button'));
  }
  return wrapper;
}

function historyMaps() {
  const groups = new Map();
  for (const item of stores.history.items) {
    const key = historyMapKey(item);
    // History arrives newest first, so a renamed map uses the latest played name.
    if (!groups.has(key)) groups.set(key, mapName(item));
  }
  return groups;
}

function renderHistorySidebar(groups, selectedMap) {
  const list = $('sidebar-history');
  const store = stores.history;
  list.replaceChildren();
  if (groups.size === 0) {
    list.append(
      element(
        'li',
        'sidebar-note',
        store.pending ? '불러오는 중…' : store.error ? '조회할 수 없습니다.' : '항목 없음',
      ),
    );
    return;
  }
  for (const [key, label] of [...groups].sort((a, b) => collator.compare(a[1], b[1]))) {
    const li = element('li');
    const anchor = link(historyMapHref(key), '');
    anchor.append(element('span', '', label));
    updateCurrent(anchor, key === selectedMap);
    li.append(anchor);
    list.append(li);
  }
}

function renderPreview(kind) {
  const host = $('recent-' + kind);
  const items = stores[kind].items.slice(0, 3);
  if (!items.length) {
    host.replaceChildren(notice(kind));
    return;
  }
  const list = element('ul', 'preview-list');
  items.forEach((item, index) => {
    const li = element('li');
    const isCodes = kind === 'codes';
    const cls = 'preview-row' + (!isCodes && index === 0 ? ' featured' : '');
    const row = link(isCodes ? codeHref(item) : matchHref(item), '', cls);
    if (isCodes) {
      row.append(
        icon('file', 'entry-icon'),
        description(item.name, language(item) + ' · v' + item.revision),
        statusChip(item),
      );
    } else {
      row.append(
        thumbnail(item),
        description(mapName(item), date(item.playedAt)),
        element('strong', 'score', score(item)),
      );
    }
    row.append(icon('chevron', 'icon-chevron'));
    li.append(row);
    list.append(li);
  });
  host.replaceChildren(list);
}

function dateValue(value) {
  const timestamp = Date.parse(value);
  return Number.isFinite(timestamp) ? timestamp : null;
}

const tableColumns = {
  codes: [
    { key: 'name', label: '이름', value: (item) => item.name },
    { key: 'language', label: '언어', value: language },
    { key: 'revision', label: '버전', value: (item) => item.revision },
    { key: 'validation', label: '검사 상태', value: validationLabel },
    { key: 'updatedAt', label: '최근 수정', value: (item) => dateValue(item.updatedAt) },
  ],
  history: [
    { key: 'map', label: '맵', value: mapName },
    { key: 'mode', label: '경기 방식', value: mode },
    { key: 'playedAt', label: '일시', value: (item) => dateValue(item.playedAt) },
    { key: 'score', label: '점수', value: (item) => item.score ?? 0 },
  ],
};

function tablePagination(label, itemCount, paging, showRows) {
  const pageCount = Math.ceil(itemCount / listPageSize);
  const nav = element('nav', 'list-pagination');
  nav.setAttribute('aria-label', label);
  nav.hidden = pageCount <= 1;
  const previous = element('button', 'button', '이전');
  const next = element('button', 'button', '다음');
  previous.type = next.type = 'button';
  previous.setAttribute('aria-label', '이전 페이지');
  next.setAttribute('aria-label', '다음 페이지');
  const status = element('span', 'list-page-status');
  status.setAttribute('role', 'status');
  nav.append(previous, status, next);

  function showPage() {
    paging.page = Math.min(Math.max(1, paging.page), pageCount);
    const start = (paging.page - 1) * listPageSize;
    showRows(start, start + listPageSize);
    status.textContent = `${number.format(paging.page)} / ${number.format(pageCount)} 페이지`;
    previous.disabled = paging.page === 1;
    next.disabled = paging.page === pageCount;
  }

  previous.onclick = () => {
    paging.page--;
    showPage();
    if (previous.disabled) next.focus({ preventScroll: true });
  };
  next.onclick = () => {
    paging.page++;
    showPage();
    if (next.disabled) previous.focus({ preventScroll: true });
  };
  return { nav, showPage };
}

function configureTable(table, columns, items, createRow, store, paginationLabel) {
  const { sort, paging } = store;
  const head = table.createTHead().insertRow();
  const body = table.tBodies[0];
  let ordered;
  const pagination = tablePagination(paginationLabel, items.length, paging, (start, end) => {
    body.replaceChildren(...ordered.slice(start, end).map(({ item }) => createRow(item)));
  });
  const headers = columns.map(({ key, label }) => {
    const cell = element('th');
    cell.scope = 'col';
    const button = element('button', 'table-sort', label);
    button.type = 'button';
    const indicator = element('span', 'sort-indicator');
    indicator.setAttribute('aria-hidden', 'true');
    button.append(indicator);
    cell.append(button);
    head.append(cell);
    button.onclick = () => {
      sort.direction =
        sort.key === key && sort.direction === 'ascending' ? 'descending' : 'ascending';
      sort.key = key;
      paging.page = 1;
      applySort();
    };
    return { key, cell, indicator };
  });
  const actions = element('th');
  actions.scope = 'col';
  actions.setAttribute('aria-label', '동작');
  head.append(actions);

  function applySort() {
    const { value } = columns.find((column) => column.key === sort.key);
    const descending = sort.direction === 'descending';
    for (const { key, cell, indicator } of headers) {
      const current = key === sort.key;
      if (current) cell.setAttribute('aria-sort', sort.direction);
      else cell.removeAttribute('aria-sort');
      indicator.textContent = current ? (descending ? '↓' : '↑') : '↕';
    }
    ordered = items.map((item) => ({ value: value(item), item }));
    ordered.sort((a, b) => {
      if (a.value == null || b.value == null)
        return Number(a.value == null) - Number(b.value == null);
      const comparison =
        typeof a.value === 'number' ? a.value - b.value : collator.compare(a.value, b.value);
      return descending ? -comparison : comparison;
    });
    pagination.showPage();
  }

  applySort();
  return pagination.nav;
}

function renderTable(kind, filter = '') {
  const panel = element('section', 'panel');
  const isCodes = kind === 'codes';
  if (isCodes) {
    const tools = element('div', 'list-tools');
    tools.append(newAlgorithmButton('button primary'));
    panel.append(tools);
  }
  const store = stores[kind];
  if (store.paging.filter !== filter) store.paging = { filter, page: 1 };
  const items = !filter
    ? store.items
    : isCodes
      ? store.items.filter((item) => (item.language || 'javascript') === filter)
      : store.items.filter((item) => historyMapKey(item) === filter);
  if (items.length === 0) {
    panel.append(notice(kind, filter));
    return panel;
  }
  const scroller = element('div', 'table-scroll');
  const table = element('table', 'record-table');
  table.setAttribute('aria-label', isCodes ? '저장한 코드' : '완료한 경기');
  table.createTBody();
  function createRow(item) {
    const row = element('tr');
    const href = isCodes ? codeHref(item) : matchHref(item, filter);
    const name = link(href, '', 'entry-link');
    name.append(
      isCodes ? icon('file', 'entry-icon') : thumbnail(item),
      isCodes ? item.name : mapName(item),
    );
    row.insertCell().append(name);
    if (isCodes) {
      row.insertCell().textContent = language(item);
      row.insertCell().textContent = 'v' + item.revision;
      row.insertCell().append(statusChip(item));
      row.insertCell().textContent = date(item.updatedAt, fullDate);
    } else {
      row.insertCell().textContent = mode(item);
      row.insertCell().textContent = date(item.playedAt, fullDate);
      row.insertCell().append(element('strong', 'score', score(item)));
    }
    const actions = row.insertCell();
    if (isCodes) {
      const group = element('div', 'code-actions');
      const remove = element('button', 'text-link delete-code-button', '삭제');
      remove.type = 'button';
      remove.dataset.deleteCode = item.id;
      remove.setAttribute('aria-label', item.name + ' 삭제');
      remove.setAttribute('aria-haspopup', 'dialog');
      remove.onclick = () => openCodeDeletion(item);
      group.append(link(href, '편집', 'text-link', true));
      if (publicationsEnabled) {
        const publish = element(
          'button',
          'text-link',
          item.publication ? `등록 관리 · v${item.publication.revision}` : '대결 상대로 등록',
        );
        publish.type = 'button';
        publish.setAttribute('aria-haspopup', 'dialog');
        publish.onclick = () => openPublication(item);
        group.append(publish);
      }
      group.append(remove);
      actions.append(group);
    } else actions.append(link(href, '결과·로그 보기', 'text-link', true));
    return row;
  }
  const pagination = configureTable(
    table,
    tableColumns[kind],
    items,
    createRow,
    store,
    isCodes ? '내 코드 페이지' : '게임 기록 페이지',
  );
  scroller.append(table);
  panel.append(scroller, pagination);
  return panel;
}

async function logPreview(path, signal) {
  const response = await fetch(path, { signal });
  if (!response.ok || !response.body) throw new Error('저장된 턴별 로그를 찾을 수 없습니다.');
  const reader = response.body.getReader();
  const decoder = new TextDecoder();
  let preview = '';
  let length = 0;
  const limit = 8192;
  try {
    while (length < limit && preview.split('\n').length < 21) {
      const { value, done } = await reader.read();
      if (done) return preview + decoder.decode();
      const chunk = value.subarray(0, limit - length);
      preview += decoder.decode(chunk, { stream: true });
      length += chunk.length;
    }
    const lines = preview.split('\n');
    lines.pop();
    return lines.slice(0, 20).join('\n') || preview;
  } finally {
    await reader.cancel().catch(() => {});
  }
}

function renderMatch(id, mapFilter) {
  const entry = stores.history.items.find(
    (item) => item.id === id && (!mapFilter || historyMapKey(item) === mapFilter),
  );
  if (!entry) {
    return stores.history.pending || stores.history.error
      ? notice('history')
      : element('p', 'empty', '경기 기록을 찾을 수 없습니다.');
  }
  const content = element('div');
  const detail = element('section', 'panel detail-panel');
  const summary = element('div', 'detail-summary');
  summary.append(element('strong', '', score(entry)), mode(entry), date(entry.playedAt, fullDate));
  if (entry.algorithmName) summary.append(entry.algorithmName);
  if (entry.opponentName) {
    const outcome = { win: '승리', draw: '무승부', loss: '패배' }[entry.duelOutcome];
    summary.append(
      [entry.opponentName, outcome && `대결 ${outcome}`, `${entry.score} 대 ${entry.opponentScore}`]
        .filter(Boolean)
        .join(' · '),
    );
  }
  if (Number.isInteger(entry.botCount)) summary.append(`봇 ${entry.botCount}명`);
  const actions = element('div', 'detail-actions');
  actions.append(
    link(mapFilter ? historyMapHref(mapFilter) : '#history', '← 게임 기록', 'button'),
    link(
      '/game?opponentHistoryId=' + encodeURIComponent(entry.id),
      '이전 코드와 대결',
      'button primary',
    ),
  );
  detail.append(element('h2', '', mapName(entry)), summary, actions);
  content.append(detail);
  if (!guidPattern.test(entry.matchId || '')) return content;

  const recording = element('details', 'panel detail-panel');
  recording.append(element('summary', '', '턴별 로그'));
  content.append(recording);
  const signal = detailRequest.signal;
  const matchPath = '/api/matches/' + encodeURIComponent(entry.matchId);
  recording.addEventListener('toggle', async () => {
    if (!recording.open || recording.dataset.loaded) return;
    recording.dataset.loaded = 'true';
    const output = element('p', 'empty', '로그를 불러오는 중…');
    recording.append(output);
    try {
      const log = await logPreview(matchPath + '/recording', signal);
      output.replaceWith(element('pre', 'detail-log', log || '기록된 턴이 없습니다.'));
      const download = link(matchPath + '/recording', '전체 JSONL 다운로드', 'button');
      download.download = entry.matchId + '.jsonl';
      recording.append(download);
    } catch (error) {
      if (!signal.aborted) output.textContent = error.message;
    }
  });
  api(matchPath, { signal })
    .then((snapshot) => {
      if (!signal.aborted && snapshot.game?.players?.length) {
        const analysis = element('section', 'panel detail-panel analysis-section table-scroll');
        renderResultAnalysis(analysis, snapshot.game.players);
        recording.before(analysis);
      }
    })
    .catch(() => {});
  return content;
}

function renderEvents(event) {
  const panel = element('section', 'panel detail-panel');
  panel.append(link('/events', '전체 이벤트전', 'button'));
  return panel;
}

async function refreshEventBanner() {
  const { banner } = await api('/api/tournaments/banner');
  $('home-event-banner').hidden = !banner;
  if (!banner) return;
  $('event-title').textContent = banner.title;
  $('home-event-link').href = `/events/${banner.tournamentId}`;
  const image = $('home-event-image');
  image.hidden = !banner.imageData;
  if (banner.imageData) image.src = banner.imageData;
  else image.removeAttribute('src');
}

function view() {
  const [page, selection, mapFilter, matchId] = location.hash.slice(1).split('/');
  if (page === 'history' && selection === 'map' && mapFilter)
    return { page, mapFilter, selection: matchId };
  return ['codes', 'history', 'events'].includes(page) ? { page, selection } : { page: 'home' };
}

function updateCurrent(linkNode, selected) {
  if (selected) linkNode.setAttribute('aria-current', 'page');
  else linkNode.removeAttribute('aria-current');
}

function render({ focus = false } = {}) {
  const { page, selection, mapFilter = '' } = view();
  const codeFilter = page === 'codes' && codeFilters.has(selection) ? selection : '';
  const mapGroups = historyMaps();
  renderHistorySidebar(mapGroups, mapFilter);
  $('nav-codes').toggleAttribute('data-active', page === 'codes');
  for (const [languageId, anchor] of codeFilters)
    updateCurrent(anchor, page === 'codes' && languageId === codeFilter);
  $('nav-history').toggleAttribute('data-active', page === 'history');
  updateCurrent($('nav-history'), page === 'history' && !mapFilter && !selection);
  $('overview').hidden = page !== 'home';
  $('workspace-page').hidden = page === 'home';
  const deleteStatus = $('code-delete-status');
  deleteStatus.hidden = page !== 'codes' || !deleteStatus.textContent;
  renderPreview('codes');
  detailRequest?.abort();
  if (page === 'home') {
    renderPreview('history');
    document.title = '홈 · Coin Hunter';
    return;
  }
  const mapLabel = mapGroups.get(mapFilter);
  const title =
    page === 'codes'
      ? codeFilter
        ? `내 코드 · ${algorithmLanguage(codeFilter).name}`
        : '내 코드'
      : page === 'history'
        ? selection
          ? '경기 결과'
          : mapLabel
            ? `게임 기록 · ${mapLabel}`
            : '게임 기록'
        : selection
          ? '알고리즘 대회'
          : '전체 이벤트';
  $('workspace-title').textContent = title;
  document.title = title + ' · Coin Hunter';
  if (page === 'history' && selection) detailRequest = new AbortController();
  const body =
    page === 'events'
      ? renderEvents(selection)
      : selection && page === 'history'
        ? renderMatch(selection, mapFilter)
        : renderTable(page, page === 'codes' ? codeFilter : mapFilter);
  $('workspace-body').replaceChildren(body);
  if (focus) $('workspace-title').focus();
}

async function refresh(kind) {
  const store = stores[kind];
  const request = ++store.request;
  store.pending = true;
  store.error = '';
  render();
  try {
    const items = await loadAccountList(store.path, store.key, { cursor: store.cursor });
    if (request !== store.request) return;
    store.items = items;
    if (kind === 'codes') {
      store.items.sort((a, b) =>
        String(b.updatedAt || '').localeCompare(String(a.updatedAt || '')),
      );
    }
  } catch (error) {
    if (request !== store.request) return;
    if (error.status === 401) location.replace('/signin');
    else store.error = error.message || '목록을 불러오지 못했습니다.';
  } finally {
    if (request === store.request) {
      store.pending = false;
      render();
    }
  }
}

function openPublication(item) {
  publicationTarget = item;
  const current = item.publication;
  const eligible =
    ['passed', 'warning'].includes(item.validation?.state) &&
    item.validation?.executionAllowed !== false;
  $('publication-description').textContent =
    `${item.name} · 현재 v${item.revision}. ${current ? `등록 v${current.revision}. ` : ''}` +
    '다른 사용자가 등록 버전과 대결할 수 있습니다. 소스 코드는 작성자에게만 보입니다.';
  $('publication-status').textContent = eligible
    ? ''
    : '코드 검사를 통과한 버전만 등록할 수 있습니다.';
  $('publication-status').hidden = eligible;
  $('publication-remove').hidden = !current;
  $('publication-save').hidden = current?.revision === item.revision;
  $('publication-save').disabled = !eligible;
  $('publication-save').textContent = current ? '등록 버전 교체' : '등록';
  publicationDialog.showModal();
}

async function updatePublication(remove) {
  const item = publicationTarget;
  const buttons = [...publicationDialog.querySelectorAll('button')];
  const disabled = buttons.map((button) => button.disabled);
  const status = $('publication-status');
  buttons.forEach((button) => (button.disabled = true));
  try {
    const query = new URLSearchParams({ expectedPublicationId: item.publication?.id || '' });
    const { publication } = await api(
      `/api/algorithms/${encodeURIComponent(item.id)}/publication?${query}`,
      remove
        ? { method: 'DELETE' }
        : { method: 'PUT', body: JSON.stringify({ revision: item.revision }) },
    );
    item.publication = publication;
    publicationDialog.close();
    render();
  } catch (error) {
    status.textContent = error.message;
    status.hidden = false;
    if (error.status === 409) void refresh('codes');
  } finally {
    buttons.forEach((button, index) => (button.disabled = disabled[index]));
  }
}

$('publication-cancel').onclick = () => publicationDialog.close();
publicationDialog.oncancel = (event) => {
  if ($('publication-cancel').disabled) event.preventDefault();
};
$('publication-form').onsubmit = (event) => {
  event.preventDefault();
  if (!$('publication-save').disabled) void updatePublication(false);
};
$('publication-remove').onclick = () => void updatePublication(true);

function openCodeDeletion(item) {
  if (deleteDialog.open) return;
  deleteTarget = item;
  $('delete-code-name').textContent = item.name;
  $('delete-code-error').hidden = true;
  $('code-delete-status').textContent = '';
  $('code-delete-status').hidden = true;
  confirmCodeDelete.disabled = false;
  deleteDialog.showModal();
}
cancelCodeDelete.onclick = () => deleteDialog.close();
deleteDialog.oncancel = (event) => {
  if (cancelCodeDelete.disabled) event.preventDefault();
};
deleteDialog.onclose = () => {
  if (deleteDialog.open) return;
  const id = deleteTarget?.id;
  deleteTarget = null;
  if (!id || view().page !== 'codes') return;
  const trigger = document.querySelector(`[data-delete-code="${CSS.escape(id)}"]`);
  (trigger ?? $('workspace-title')).focus({ preventScroll: true });
};
$('delete-code-form').onsubmit = async (event) => {
  event.preventDefault();
  if (!deleteTarget || confirmCodeDelete.disabled) return;
  const { id, name, revision } = deleteTarget;
  const errorMessage = $('delete-code-error');
  let stale = false;
  errorMessage.hidden = true;
  confirmCodeDelete.disabled = cancelCodeDelete.disabled = true;
  confirmCodeDelete.textContent = '삭제 중…';
  try {
    const query = new URLSearchParams({ revision });
    await api(`/api/algorithms/${encodeURIComponent(id)}?${query}`, { method: 'DELETE' });
    stores.codes.items = stores.codes.items.filter((item) => item.id !== id);
    $('code-delete-status').textContent = `“${name}” 코드를 삭제했습니다.`;
    deleteDialog.close();
    void refresh('codes');
  } catch (error) {
    if (error.status === 401) {
      location.replace('/signin');
      return;
    }
    stale = error.status === 409 || error.status === 404;
    errorMessage.textContent = error.message;
    errorMessage.hidden = false;
    if (stale) void refresh('codes');
  } finally {
    confirmCodeDelete.textContent = '삭제';
    confirmCodeDelete.disabled = stale;
    cancelCodeDelete.disabled = false;
  }
};

function portrait(canvas, avatarId) {
  const ctx = canvas.getContext('2d');
  ctx.clearRect(0, 0, canvas.width, canvas.height);
  drawCharacter(ctx, avatarId, canvas.width * 0.5, canvas.height * 1.49, canvas.height * 1.57);
}

function profile() {
  $('profile-name').textContent = user.nickname || '플레이어';
  const avatar = $('profile-avatar');
  void loadPortraits()
    .then(() => {
      portrait(avatar, user.avatarId || 'kobi');
      avatar.dataset.rendered = '';
    })
    .catch(() => {});
}

function configureProfile() {
  const menu = $('profile-menu');
  const dialog = $('profile-dialog');
  const form = $('profile-form');
  profile();
  menu.hidden = false;
  configureAdminLink($('go-admin'), user);
  for (const character of CHARACTERS) {
    const label = element('label');
    const input = element('input');
    input.type = 'radio';
    input.name = 'avatarId';
    input.value = character.id;
    const canvas = element('canvas');
    canvas.width = canvas.height = 64;
    canvas.setAttribute('aria-hidden', 'true');
    label.append(input, canvas, character.name);
    $('avatar-options').append(label);
    void loadPortraits()
      .then(() => portrait(canvas, character.id))
      .catch(() => {});
  }
  $('edit-profile').onclick = () => {
    menu.open = false;
    $('nickname').value = user.nickname || '';
    form.elements.avatarId.value = user.avatarId || 'kobi';
    $('profile-error').hidden = true;
    dialog.showModal();
  };
  $('cancel-profile').onclick = () => dialog.close();
  dialog.addEventListener('close', () => menu.querySelector('summary').focus());
  form.onsubmit = async (event) => {
    event.preventDefault();
    const save = $('save-profile');
    const errorMessage = $('profile-error');
    const value = Object.fromEntries(new FormData(form));
    save.disabled = true;
    errorMessage.hidden = true;
    try {
      const saved = await api('/api/profile', { method: 'PUT', body: JSON.stringify(value) });
      Object.assign(user, saved);
      profile();
      dialog.close();
    } catch (error) {
      errorMessage.textContent = error.message;
      errorMessage.hidden = false;
    } finally {
      save.disabled = false;
    }
  };
  $('logout').onclick = async () => {
    if (!confirm('로그아웃하면 실행 중인 테스트가 종료됩니다. 계속할까요?')) return;
    try {
      await api('/api/auth/logout', { method: 'POST', body: '{}' });
      location.assign('/signin');
    } catch (error) {
      alert(error.message);
    }
  };
  document.addEventListener('click', (event) => {
    if (!menu.contains(event.target)) menu.open = false;
  });
  menu.addEventListener('keydown', (event) => {
    if (event.key !== 'Escape') return;
    menu.open = false;
    menu.querySelector('summary').focus();
  });
}

async function start() {
  const session = await api('/api/session');
  if (!session.user) {
    location.replace('/signin');
    return;
  }
  user = session.user;
  void refreshEventBanner().catch(() => {});
  configureProfile();
  const languages = api('/api/languages').catch(() => DEFAULT_CAPABILITIES);
  void languages.then((capabilities) => {
    publicationsEnabled = capabilities.registeredOpponents === true;
    if (publicationsEnabled) render();
  });
  const openNewAlgorithm = createNewAlgorithmDialog($('new-dialog'), async (details) => {
    const item = await createAlgorithm(details);
    location.assign(codeHref(item));
    return true;
  });
  $('home-shell').addEventListener('click', (event) => {
    if (event.target.closest('[data-new-algorithm]')) void openNewAlgorithm(languages);
  });
  $('entry-status').hidden = true;
  $('home-shell').hidden = false;
  for (const button of document.querySelectorAll('.nav-toggle')) {
    const group = $(button.getAttribute('aria-controls'));
    const toggle = (open) => {
      button.setAttribute('aria-expanded', String(open));
      group.hidden = !open;
    };
    toggle(!matchMedia('(max-width: 580px)').matches);
    button.onclick = () => toggle(group.hidden);
  }
  window.addEventListener('hashchange', () => render({ focus: true }));
  render();
  void refresh('codes');
  void refresh('history');
  void api('/api/maps')
    .then((result) => {
      for (const map of result.maps) maps.set(map.id, map);
      if (!view().selection) render();
    })
    .catch(() => {});
  window.addEventListener('pageshow', (event) => {
    if (event.persisted) {
      void refresh('codes');
      void refresh('history');
      void refreshEventBanner().catch(() => {});
    }
  });
}

start().catch((error) => {
  $('entry-status').textContent = error.message;
});
