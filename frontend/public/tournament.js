import { api, accountBar, loadAccountList } from './account.js';

const $ = (id) => document.getElementById(id);
const id = location.pathname.split('/')[2];
const label = {
  scheduled: '모집 예정',
  recruiting: '모집 중',
  closed: '접수 마감',
  cancelled: '미개최',
  qualifying: '예선 진행',
  'bracket-ready': '대진 편성 대기',
  'bracket-confirmed': '본선 대진 확정',
  'main-running': '본선 진행',
  'main-review': '판정 확인 중',
  completed: '대회 종료',
};
const date = (value) => new Date(value).toLocaleString('ko-KR');
let detail,
  codes = [],
  pending,
  pollTimer,
  busy = false;
const eventView = new AbortController();
const pages = { live: 1, completed: 1, 'qualification-list': 1 };
const pageRequests = {};
const roundNames = {
  qualifier: '예선',
  round16: '16강',
  quarterfinal: '8강',
  semifinal: '4강',
  final: '결승',
};
const gameStates = {
  reserved: '준비 대기',
  prepared: '준비 중',
  running: '진행 중',
  'awaiting-records': '결과 기록 중',
  cancelling: '복구 확인 중',
  accepted: '결과 확정',
  waiting: '대기',
  'waiting-start': '시작 대기',
  regular: '정규 차전 진행',
  tiebreak: '결정전',
  'timing-missing': '판정 대기',
  'needs-review': '관리자 확인',
  confirmed: '진출 확정',
  invalid: '재실행 대기',
};
const bases = {
  score: '정규 점수',
  'tiebreak-score': '결정전 점수',
  'tiebreak-time': '호출시간 합',
  'submission-order': '접수 순번',
  'initialization-failure': '초기화 성공 여부',
};
const gamePath = (executionId) => `/events/${id}/games/${executionId}`;
function node(tag, text, className) {
  const element = document.createElement(tag);
  if (text !== undefined) element.textContent = text;
  if (className) element.className = className;
  return element;
}
function gameLink(executionId, text) {
  const link = node('a', text, 'event-button-link');
  link.href = gamePath(executionId);
  return link;
}
function playerName(player) {
  return player.bot
    ? player.nickname
    : `${player.nickname} · ${player.algorithmName} · ${player.language === 'csharp' ? 'C#' : 'JS'}`;
}
function renderGameList(kind, data) {
  const host = $(kind + '-games');
  $(kind + '-count').textContent = data.total;
  host.replaceChildren();
  if (!data.items.length)
    host.append(
      node(
        'p',
        kind === 'live' ? '진행 중인 경기가 없습니다.' : '완료된 경기가 없습니다.',
        'event-muted',
      ),
    );
  for (const game of data.items) {
    const card = node('article', undefined, 'spectator-game');
    const leg =
      game.kind === 'tiebreak' ? '결정전' : game.kind === 'qualifier' ? '예선' : `${game.leg}차전`;
    card.append(
      node('h3', `${roundNames[game.round]} ${game.groupOrder}조 · ${leg}`),
      node('span', game.reviewRequired ? '판정 확인 중' : gameStates[game.state] || game.state, 'event-chip'),
    );
    const players = node('ul');
    for (const player of game.players) {
      const line = node(
        'li',
        playerName(player) + (player.score == null ? '' : ` · ${player.score}점`) +
          (player.initializationFailed ? ' · 초기화 실패' : ''),
        player.mine ? 'my-entrant' : '',
      );
      players.append(line);
    }
    card.append(
      players,
      gameLink(game.executionId, game.reviewRequired ? '판정 확인' : game.replayAvailable ? '결과 · 리플레이' : '지금 관전'),
    );
    host.append(card);
  }
}
function renderQualification(data) {
  const body = $('qualification-list-rows');
  body.replaceChildren();
  for (const row of data.items) {
    const tr = node('tr', undefined, row.mine ? 'my-entrant' : '');
    const judgement = row.reviewRequired ? '판정 확인 중' :
      row.selected == null ? gameStates[row.state] || row.state : row.selected ? '진출' : '탈락';
    for (const text of [
      row.nickname,
      `${row.algorithmName} · ${row.language === 'csharp' ? 'C#' : 'JS'}`,
      row.initializationFailed ? `${row.score ?? 0} · 초기화 실패` : row.score ?? '—',
      row.rank ?? '—',
      judgement +
        (row.timingNs == null ? '' : ` · ${(row.timingNs / 1000000).toFixed(6)} ms`) +
        (row.submissionOrder == null ? '' : ` · 접수 ${row.submissionOrder}번`),
    ])
      tr.append(node('td', String(text)));
    const cell = node('td');
    if (row.executionId)
      cell.append(gameLink(row.executionId, row.gameReviewRequired ? '판정 확인' : row.state === 'accepted' ? '리플레이' : '관전'));
    tr.append(cell);
    body.append(tr);
  }
}
async function listPage(kind) {
  const request = (pageRequests[kind] || 0) + 1;
  pageRequests[kind] = request;
  const endpoint = kind === 'qualification-list' ? 'qualification?' : `games?state=${kind}&`;
  let result = await readEvent(`/${endpoint}page=${pages[kind]}`);
  if (eventView.signal.aborted || pageRequests[kind] !== request) return;
  const last = Math.max(1, Math.ceil(result.total / result.pageSize));
  if (pages[kind] > last) {
    pages[kind] = last;
    result = await readEvent(`/${endpoint}page=${last}`);
    if (eventView.signal.aborted || pageRequests[kind] !== request) return;
  }
  $(kind + '-page').textContent = `${result.page} / ${last}`;
  $(kind + '-prev').disabled = result.page <= 1;
  $(kind + '-next').disabled = result.page >= last;
  if (kind === 'qualification-list') renderQualification(result);
  else renderGameList(kind, result);
}
for (const kind of Object.keys(pages)) {
  for (const [button, delta] of [
    ['prev', -1],
    ['next', 1],
  ]) {
    $(kind + '-' + button).onclick = async () => {
      pages[kind] = Math.max(1, pages[kind] + delta);
      try {
        await listPage(kind);
      } catch (error) {
        handleError(error);
      }
    };
  }
}
function renderBracket(data) {
  if (eventView.signal.aborted) return;
  const host = $('bracket-rounds');
  const scroll = host.scrollLeft;
  host.replaceChildren();
  let mine;
  for (const round of data.rounds) {
    const column = node('section', undefined, 'bracket-round');
    column.append(
      node('h3', `${roundNames[round.round]} · ${round.completed}/${round.total} 확정`),
    );
    for (const group of round.groups) {
      const card = node('article', undefined, 'bracket-card');
      card.id = `group-${group.id}`;
      if (group.slots.some((slot) => slot.player?.mine)) {
        card.classList.add('my-group');
        mine = card.id;
      }
      card.append(
        node('h4', group.order + '조'),
        node('span', gameStates[group.state] || group.state, 'event-chip'),
        node(
          'p',
          `정규 ${group.regularCompleted}/${group.regularTotal} · ${round.round === 'final' ? '결승' : group.advanceCount + '명 진출'}`,
          'event-muted',
        ),
      );
      if (group.basis) card.append(node('p', `판정 · ${bases[group.basis]}`, 'event-muted'));
      const slots = node('ul', undefined, 'bracket-entrants');
      for (const slot of group.slots) {
        const player = slot.player;
        const row = node('li', undefined, player?.mine ? 'my-entrant' : '');
        row.append(
          node(
            'strong',
            player?.nickname ||
              (slot.from
                ? `${roundNames[slot.from.round]} ${slot.from.order}조 ${slot.from.rank}위`
                : '출전 대기'),
          ),
        );
        if (player && !player.bot)
          row.append(
            node(
              'small',
              `${player.algorithmName} · ${player.language === 'csharp' ? 'C#' : 'JS'}`,
            ),
          );
        if (slot.ranking) {
          const r = slot.ranking;
          row.append(
            node(
              'span',
              `${r.rank}위 · ${r.score}점` +
                (r.tiebreakScore == null ? '' : ` · 결정전 ${r.tiebreakScore}점`) +
                (r.timingNs == null ? '' : ` · ${(r.timingNs / 1000000).toFixed(6)} ms`) +
                (r.submissionOrder == null ? '' : ` · 접수 ${r.submissionOrder}번`) +
                (r.confirmed && round.round === 'final'
                  ? r.rank === 1
                    ? ' · 우승'
                    : ' · 준우승'
                  : r.confirmed && r.rank <= group.advanceCount
                    ? ' · 진출'
                    : ''),
            ),
          );
        }
        slots.append(row);
      }
      card.append(slots);
      for (const fixture of group.games) {
        const row = node('div', undefined, 'bracket-game');
        row.append(
          node(
            'span',
            `${fixture.kind === 'tiebreak' ? '결정전' : fixture.leg + '차전'} · ${gameStates[fixture.state] || fixture.state}`,
          ),
        );
        if (fixture.game) {
          row.append(
            gameLink(fixture.game.executionId, fixture.game.replayAvailable ? '리플레이' : '관전'),
          );
          if (fixture.game.replayAvailable)
            row.append(
              node(
                'small',
                fixture.game.players.map((p) => `${p.nickname} ${p.score}점`).join(' · '),
              ),
            );
        }
        card.append(row);
      }
      for (const next of group.next) {
        const link = node(
          'a',
          `${next.rank}위 → ${roundNames[next.round]} ${next.order}조`,
          'bracket-next',
        );
        link.href = '#group-' + next.groupId;
        card.append(link);
      }
      column.append(card);
    }
    host.append(column);
  }
  host.scrollLeft = scroll;
  $('my-bracket-link').hidden = !mine;
  if (mine) $('my-bracket-link').href = '#' + mine;
}
async function refreshCompetitionViews() {
  const qualification = detail.competition?.qualification;
  const closed = !['scheduled', 'recruiting', 'cancelled'].includes(detail.tournament.status);
  $('qualification-list').hidden = !closed || !qualification?.total;
  $('public-bracket').hidden = !detail.competition?.bracketConfirmed;
  $('public-games').hidden = !closed;
  const tasks = [];
  if (!$('qualification-list').hidden) tasks.push(listPage('qualification-list'));
  if (!$('public-bracket').hidden) tasks.push(readEvent('/bracket').then(renderBracket));
  if (!$('public-games').hidden) tasks.push(listPage('live'), listPage('completed'));
  await Promise.all(tasks);
}
const feedback = (message, error = false) => {
  $('feedback').textContent = message;
  $('feedback').classList.toggle('error', error);
};
function handleError(error) {
  if (eventView.signal.aborted) return;
  if (error.status === 401)
    location.replace(`/signin?next=${encodeURIComponent(location.pathname)}`);
  else feedback(error.message, true);
}
function closeEventView() {
  eventView.abort();
  clearTimeout(pollTimer);
  detail = undefined;
  codes = [];
  pending = undefined;
  const section = $('event-detail');
  section.hidden = true;
  section.replaceChildren();
  document.title = '이벤트전 · Coin Hunter';
  $('back-link').href = '/events';
  $('back-link').textContent = '← 전체 이벤트';
  feedback('대회를 찾을 수 없습니다.', true);
}
async function readEvent(suffix = '') {
  try {
    return await api(`/api/tournaments/${id}${suffix}`, { signal: eventView.signal });
  } catch (error) {
    if (error.status === 404 && !eventView.signal.aborted) closeEventView();
    throw error;
  }
}
function renderList(items) {
  $('event-list').hidden = false;
  $('events').replaceChildren();
  if (!items.length)
    $('events').append(
      Object.assign(document.createElement('p'), { textContent: '현재 게시된 대회가 없습니다.' }),
    );
  for (const event of items) {
    const card = document.createElement('a');
    card.className = 'event-card event-link';
    card.href = `/events/${event.id}`;
    const status = document.createElement('span');
    status.className = 'event-chip';
    status.textContent = label[event.status];
    const title = document.createElement('h2');
    title.textContent = event.name;
    const dates = document.createElement('p');
    dates.textContent = `제출 마감 ${date(event.submissionDeadline)} · ${event.participants}명`;
    card.append(status, title, dates);
    $('events').append(card);
  }
}
function renderDetail() {
  if (eventView.signal.aborted) return;
  const { tournament: e, submission: s } = detail;
  document.title = `${e.name} · Coin Hunter`;
  $('event-detail').hidden = false;
  $('back-link').href = '/events';
  $('back-link').textContent = '← 전체 이벤트';
  $('event-name').textContent = e.name;
  $('event-description').textContent = e.description;
  $('event-status').textContent = label[e.status];
  $('event-attendance').textContent = `${e.participants}${e.capacity ? ` / ${e.capacity}` : ''}명`;
  $('opens').textContent = date(e.opensAt);
  $('deadline').textContent = date(e.submissionDeadline);
  $('starts').textContent = date(e.startsAt);
  $('my-submission').textContent = s
    ? `${s.name} · ${s.language === 'csharp' ? 'C#' : 'JS'} · v${s.revision} · ${s.confirmed ? '확정' : '제출됨'}`
    : '제출한 코드가 없습니다.';
  const open = e.status === 'recruiting' && !s?.confirmed;
  $('submit-form').hidden = !open;
  $('confirm-code').hidden = !open || !s;
  $('submit-code').textContent = s ? '출전 코드 교체' : '참가 신청';
  const selected = $('algorithm').value;
  $('algorithm').replaceChildren(new Option('검사를 통과한 코드 선택', ''));
  for (const code of codes)
    $('algorithm').add(
      new Option(
        `${code.name} · ${code.language === 'csharp' ? 'C#' : 'JS'} · v${code.revision}`,
        code.id,
      ),
    );
  if (codes.some((c) => c.id === selected)) $('algorithm').value = selected;
  $('submit-code').disabled = busy || !codes.length;
  $('confirm-code').disabled = busy;
  $('submission-help').textContent = s?.confirmed
    ? '확정된 코드로 대회에 출전합니다.'
    : open
      ? '마감 전까지 교체할 수 있으며 출전 확정 또는 마감 시 잠깁니다.'
      : e.status === 'cancelled'
        ? '확정 참가자가 8명 미만으로 대회가 열리지 않습니다.'
        : '참가 신청은 모집 기간에 가능합니다.';
  const qualification = detail.competition?.qualification;
  $('qualification-summary').hidden =
    !qualification?.total || ['scheduled', 'recruiting', 'cancelled'].includes(e.status);
  if (qualification?.total) {
    $('qualification-summary-progress').textContent =
      `${qualification.total}명 중 ${qualification.completed}명 완료 · 진행/준비 ${qualification.active} · 대기 ${qualification.waiting}`;
    const mine = qualification.mine;
    $('qualification-summary-result').textContent = qualification.reviewRequired
      ? '예선 선발 결과를 확인하고 있습니다.'
      : mine
      ? `내 결과 · ${mine.score}점 · ${mine.rank}위 · ${mine.selected ? '본선 진출' : '탈락'}` +
        (mine.initializationFailed ? ' · 초기화 실패' : '') +
        (mine.timingNs == null ? '' : ` · 호출시간 합 ${(mine.timingNs / 1000000).toFixed(6)} ms`) +
        (mine.submissionOrder == null ? '' : ` · 접수 순번 ${mine.submissionOrder}`)
      : qualification.selectionReady
        ? '예선 선발이 완료되었습니다.'
        : '모든 예선 경기 완료 및 판정 후 선발 결과가 표시됩니다.';
  }
  const main = detail.competition?.main;
  $('main-summary').hidden = !detail.competition?.bracketConfirmed;
  if (main) {
    $('main-summary-progress').textContent =
      `전체 ${main.totalGroups}개 조 중 ${main.confirmedGroups}개 조 결과 확정`;
    $('main-summary-result').textContent = main.reviewRequired
      ? '공식 경기 결과를 확인하고 있습니다.'
      : main.completedAt && main.winner
        ? `우승 · ${main.winner.nickname} · 결승 정규 차전 ${main.winner.score}점`
        : '';
  }
}
async function refresh() {
  const current = await readEvent();
  if (eventView.signal.aborted) return;
  detail = current;
  renderDetail();
  await refreshCompetitionViews();
}
$('submit-form').onsubmit = async (event) => {
  event.preventDefault();
  if (busy) return;
  const code = codes.find((c) => c.id === $('algorithm').value);
  if (!code) return;
  if (!pending || pending.algorithmId !== code.id || pending.revision !== code.revision)
    pending = { requestId: crypto.randomUUID(), algorithmId: code.id, revision: code.revision };
  busy = true;
  renderDetail();
  try {
    await api(`/api/tournaments/${id}/submissions`, {
      method: 'POST',
      body: JSON.stringify(pending),
      signal: eventView.signal,
    });
    pending = null;
    await refresh();
    if (!eventView.signal.aborted) feedback('출전 코드를 제출했습니다.');
  } catch (error) {
    handleError(error);
  } finally {
    busy = false;
    renderDetail();
  }
};
$('confirm-code').onclick = async () => {
  if (
    busy ||
    !detail.submission ||
    !confirm('이 코드로 출전을 확정하시겠습니까? 확정 후에는 교체할 수 없습니다.')
  )
    return;
  busy = true;
  renderDetail();
  try {
    await api(`/api/tournaments/${id}/submissions/${detail.submission.id}/confirm`, {
      method: 'POST',
      body: '{}',
      signal: eventView.signal,
    });
    await refresh();
    if (!eventView.signal.aborted) feedback('출전 코드를 확정했습니다.');
  } catch (error) {
    handleError(error);
  } finally {
    busy = false;
    renderDetail();
  }
};
try {
  const session = await accountBar();
  if (!session.user) location.replace(`/signin?next=${encodeURIComponent(location.pathname)}`);
  else if (id) {
    await refresh();
    codes = (await loadAccountList('/api/algorithms', 'algorithms')).filter(
      (c) =>
        ['passed', 'warning'].includes(c.validation?.state) &&
        (c.language !== 'csharp' || c.validation?.executionAllowed),
    );
    renderDetail();
    feedback('');
    async function poll() {
      if (eventView.signal.aborted) return;
      try {
        if (busy) await readEvent();
        else await refresh();
      } catch (error) {
        handleError(error);
      }
      if (eventView.signal.aborted) return;
      const active = ['qualifying', 'main-running'].includes(detail?.tournament.status);
      pollTimer = setTimeout(poll, active ? 5000 : 15000);
    }
    pollTimer = setTimeout(poll, 5000);
  } else {
    renderList((await api('/api/tournaments')).tournaments);
    feedback('');
  }
} catch (error) {
  handleError(error);
}
