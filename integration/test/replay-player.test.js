import test from 'node:test';
import assert from 'node:assert/strict';
import { ReplayPlayer } from '../../frontend/public/replay-player.js';

const frames = Array.from({ length: 5 }, (_, index) => ({
  index,
  timeMs: index * 100,
  game: {
    serverTime: 1000 + index * 100,
    status: index === 4 ? 'finished' : 'playing',
    score: index * 10,
  },
}));
const page = (first) => ({
  resultVersion: 1,
  durationMs: 400,
  totalFrames: frames.length,
  frames: frames.slice(first, first + 2),
});
const load = async (query) => page(query.offset ?? Math.min(4, Math.floor(query.atMs / 100)));
const flush = () => new Promise((resolve) => setTimeout(resolve, 0));

test('replay seeks to the recorded board at or before the requested time and crosses bounded pages', async () => {
  const rendered = [];
  const errors = [];
  const player = new ReplayPlayer(
    load,
    (game, time) => rendered.push([game.score, time]),
    () => {},
    (error) => errors.push(error),
  );
  await player.seek(250);
  assert.deepEqual(rendered.at(-1), [20, 1250]);
  await player.seek(0);
  assert.deepEqual(rendered.at(-1), [0, 1000]);
  player.play();
  player.tick(player.anchor + 150);
  await flush();
  assert.equal(player.frames.length, 3);
  player.tick(player.anchor + 250);
  assert.deepEqual(rendered.at(-1), [20, 1250]);
  await player.seek(400);
  assert.deepEqual(rendered.at(-1), [40, 1400]);
  assert.equal(player.playing, false);
  assert.deepEqual(errors, []);
});

test('a stale replay page cannot replace a newer seek', async () => {
  const requests = [];
  const rendered = [];
  const player = new ReplayPlayer(
    (query) => new Promise((resolve) => requests.push({ query, resolve })),
    (game) => rendered.push(game.score),
    () => {},
    (error) => {
      throw error;
    },
  );
  const first = player.seek(0);
  const latest = player.seek(300);
  requests[1].resolve(page(3));
  await latest;
  requests[0].resolve(page(0));
  await first;
  assert.deepEqual(rendered, [30]);
});
