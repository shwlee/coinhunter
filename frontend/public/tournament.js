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
  busy = false;
const feedback = (message, error = false) => {
  $('feedback').textContent = message;
  $('feedback').classList.toggle('error', error);
};
function handleError(error) {
  if (error.status === 401)
    location.replace(`/signin?next=${encodeURIComponent(location.pathname)}`);
  else feedback(error.message, true);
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
    $('qualification-summary-result').textContent = mine
      ? `내 결과 · ${mine.score}점 · ${mine.rank}위 · ${mine.selected ? '본선 진출' : '탈락'}` +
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
  detail = await api(`/api/tournaments/${id}`);
  renderDetail();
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
    });
    pending = null;
    await refresh();
    feedback('출전 코드를 제출했습니다.');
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
    });
    await refresh();
    feedback('출전 코드를 확정했습니다.');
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
    setInterval(() => {
      if (!busy) void refresh().catch(handleError);
    }, 15000);
  } else {
    renderList((await api('/api/tournaments')).tournaments);
    feedback('');
  }
} catch (error) {
  handleError(error);
}
