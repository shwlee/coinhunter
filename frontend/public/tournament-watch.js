import { api, accountBar } from './account.js';
import { loadCharacters } from './character-renderer.js';
import { loadCoins } from './coin-renderer.js';
import { drawGameBoard } from './board-renderer.js';
import { GamePresentation } from './game-presentation.js';
import { ReplayPlayer } from './replay-player.js';

const $ = (id) => document.getElementById(id);
const [, , tournamentId, , executionId] = location.pathname.split('/');
const path = `/api/tournaments/${tournamentId}/games/${executionId}`;
const presentation = new GamePresentation({ delayMs: 100 });
const labels = {
  qualifier: '예선',
  round16: '16강',
  quarterfinal: '8강',
  semifinal: '4강',
  final: '결승',
};
const states = {
  reserved: '준비 대기',
  prepared: '준비 중',
  running: '진행 중',
  'awaiting-records': '기록 확정 중',
  cancelling: '복구 확인 중',
  accepted: '경기 종료',
  reconnecting: '재연결 중',
  unavailable: '관전 종료',
};
let game,
  stream,
  retryTimer,
  replay,
  mode = 'live',
  lastScores = '',
  dragging = false,
  disposed = false;
const format = (ms) => {
  const seconds = Math.floor(Math.max(0, ms) / 1000);
  return `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')}`;
};
function node(tag, text, className) {
  const element = document.createElement(tag);
  if (text !== undefined) element.textContent = text;
  if (className) element.className = className;
  return element;
}
function feedback(text) {
  $('watch-feedback').textContent = text;
}
function signin() {
  location.replace('/signin?next=' + encodeURIComponent(location.pathname));
}
function renderScores(host, board = null) {
  const data = game.players
    .map((player) => ({
      ...player,
      score: board
        ? (board.players.find((p) => p.id === player.playerId)?.score ?? 0)
        : (player.score ?? 0),
    }))
    .sort((a, b) => b.score - a.score || a.playerId - b.playerId);
  const signature = JSON.stringify(data);
  if (host.dataset.scores === signature) return;
  host.dataset.scores = signature;
  host.replaceChildren();
  for (const player of data) {
    const card = node('div', undefined, `watch-player${player.mine ? ' my-entrant' : ''}`);
    card.dataset.player = player.playerId;
    const rank = 1 + data.filter((other) => other.score > player.score).length;
    card.append(
      node('span', `P${player.playerId + 1} · ${rank}위`, 'watch-player-rank'),
      node('strong', player.nickname),
      node(
        'small',
        player.bot
          ? '봇'
          : `${player.algorithmName} · ${player.language === 'csharp' ? 'C#' : 'JS'}`,
      ),
      node('b', `${player.score}점`, 'watch-score'),
    );
    host.append(card);
  }
}
function board(frame, time) {
  $('watch-board').hidden = false;
  $('board-waiting').hidden = true;
  $('watch-clock').textContent =
    frame.status === 'hurryup'
      ? 'HURRY UP'
      : frame.status === 'finished'
        ? 'GAME OVER'
        : format(Math.max(0, frame.remainingMs - (time - frame.serverTime)));
  drawGameBoard($('watch-board'), frame, time);
  const scoreKey = frame.players.map((p) => p.score).join(',');
  if (scoreKey !== lastScores) {
    lastScores = scoreKey;
    renderScores($('watch-scores'), frame);
  }
}
function closeStream() {
  stream?.close();
  stream = null;
  clearTimeout(retryTimer);
}
function unavailable(message) {
  closeStream();
  replay?.dispose();
  $('watch-state').textContent = '관전 종료';
  $('watch-board').hidden = true;
  $('replay-controls').hidden = true;
  $('board-waiting').hidden = false;
  $('board-waiting').textContent = message;
  presentation.reset();
}
function handleError(error) {
  if (error.status === 401) signin();
  else if (error.status === 404) unavailable('이 경기는 종료되거나 공식 실행이 교체되었습니다.');
  else feedback(error.message);
}
function reconnect() {
  closeStream();
  if (disposed || mode !== 'live') return;
  retryTimer = setTimeout(async () => {
    try {
      await refresh();
    } catch (error) {
      handleError(error);
      if (error.status !== 401 && error.status !== 404) reconnect();
    }
  }, 1500);
}
function connect() {
  closeStream();
  presentation.reset();
  const source = new EventSource(path + '/events');
  stream = source;
  source.addEventListener('snapshot', (event) => {
    if (source !== stream) return;
    presentation.push(JSON.parse(event.data), performance.now());
    feedback('');
  });
  source.addEventListener('status', (event) => {
    if (source !== stream) return;
    const update = JSON.parse(event.data);
    if (update.state === 'unauthorized') {
      closeStream();
      signin();
      return;
    }
    if (update.state === 'unavailable') {
      unavailable('공식 경기 관전이 종료되었습니다.');
      return;
    }
    $('watch-state').textContent = states[update.state] || update.state;
    if (update.terminal) reconnect();
  });
  source.onerror = () => {
    if (source !== stream) return;
    $('watch-state').textContent = '재연결 중';
    reconnect();
  };
}
function replayState(value) {
  $('replay-timeline').max = Math.ceil(value.duration);
  if (!dragging) $('replay-timeline').value = value.time;
  $('replay-current').textContent = format(
    dragging ? Number($('replay-timeline').value) : value.time,
  );
  $('replay-duration').textContent = format(value.duration);
  $('replay-play').textContent = value.loading
    ? '기록 준비 중'
    : value.playing
      ? '일시 정지'
      : '재생';
  $('replay-play').disabled = value.loading;
}
async function loadReplayPage(query, signal) {
  while (!signal.aborted) {
    try {
      const page = await api(path + '/replay?' + new URLSearchParams(query), { signal });
      feedback('');
      return page;
    } catch (error) {
      if (error.code !== 'replay_preparing') throw error;
      feedback('리플레이 기록을 준비하고 있습니다.');
      await new Promise((resolve) => setTimeout(resolve, 800));
    }
  }
  throw new DOMException('Replay request cancelled', 'AbortError');
}
async function startReplay() {
  closeStream();
  mode = 'replay';
  $('watch-mode').textContent = '리플레이';
  $('watch-state').textContent = '결과 확정';
  $('watch-result').hidden = false;
  renderScores($('watch-final-scores'));
  $('replay-controls').hidden = false;
  $('board-waiting').textContent = '경기 기록을 불러오는 중입니다.';
  presentation.reset();
  lastScores = '';
  if (!replay) {
    replay = new ReplayPlayer(loadReplayPage, board, replayState, handleError);
    await replay.seek(0);
  }
}
async function refresh() {
  game = await api(path);
  $('watch-title').textContent =
    `${labels[game.round]} ${game.groupOrder}조 · ${game.kind === 'tiebreak' ? '결정전' : game.kind === 'qualifier' ? '예선' : game.leg + '차전'}`;
  $('watch-state').textContent = states[game.state] || game.state;
  renderScores($('watch-scores'));
  if (game.replayAvailable) await startReplay();
  else connect();
}
$('replay-play').onclick = () => {
  if (!replay) return;
  if (!replay.frames.length) {
    void replay.seek(0);
    return;
  }
  replay.playing ? replay.pause() : replay.play();
};
$('replay-start').onclick = () => {
  if (replay) void replay.seek(0, replay.playing);
};
$('replay-end').onclick = () => {
  if (replay) void replay.seek(replay.duration);
};
$('replay-timeline').oninput = () => {
  dragging = true;
  $('replay-current').textContent = format(Number($('replay-timeline').value));
};
$('replay-timeline').onchange = () => {
  dragging = false;
  if (replay) void replay.seek(Number($('replay-timeline').value), replay.playing);
};
function render(now) {
  if (disposed) return;
  if (mode === 'live') {
    const view = presentation.sample(now);
    if (view) board(view.game, view.time);
  } else replay?.tick(now);
  requestAnimationFrame(render);
}
window.addEventListener('pagehide', () => {
  disposed = true;
  closeStream();
  replay?.dispose();
});
window.addEventListener('pageshow', (event) => {
  if (event.persisted) location.reload();
});
$('watch-back').href = `/events/${tournamentId}`;
try {
  if (!(await accountBar()).user) signin();
  else {
    await Promise.all([loadCharacters(), loadCoins()]);
    await refresh();
    requestAnimationFrame(render);
  }
} catch (error) {
  handleError(error);
}
