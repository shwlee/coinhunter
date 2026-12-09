import test from 'node:test';
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { createGameServer } from '../scripts/legacy-server.js';

test('legacy server waits for a separate start request after preparing a match', async (t) => {
  const { server, close } = createGameServer();
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  t.after(close);
  const base = `http://127.0.0.1:${server.address().port}`;
  const mapsResponse = await fetch(base + '/api/maps');
  const cookie = mapsResponse.headers.get('set-cookie').split(';')[0];
  const { maps } = await mapsResponse.json();
  const prepare = (key) =>
    fetch(base + '/api/matches/prepare', {
      method: 'POST',
      headers: { cookie, 'Content-Type': 'application/json', 'Idempotency-Key': key },
      body: JSON.stringify({
        mapId: maps[0].id,
        dummyCount: 0,
        blackMatter: false,
        destroyWalls: false,
        source:
          'module.exports = class { initialize() {} getName() { return "ready"; } moveNext() { return -1; } };',
      }),
    });
  const key = randomUUID();
  const initial = await prepare(key);
  assert.equal(initial.status, 201);
  const { id: cancelledId } = await initial.json();
  const cancelUrl = `${base}/api/matches/prepare/${key}`;
  const cancelledUrl = `${base}/api/matches/${cancelledId}`;
  assert.equal((await fetch(cancelUrl, { method: 'DELETE' })).status, 200);
  assert.equal((await fetch(cancelledUrl, { headers: { cookie } })).status, 409);
  assert.equal((await fetch(cancelUrl, { method: 'DELETE', headers: { cookie } })).status, 200);
  assert.equal(
    (await fetch(`${cancelledUrl}/start`, { method: 'POST', headers: { cookie } })).status,
    409,
  );
  const prepared = await prepare(randomUUID());
  assert.equal(prepared.status, 201);
  const { id, state, players } = await prepared.json();
  assert.equal(state, 'prepared');
  assert.deepEqual(players, [
    {
      id: 0,
      name: 'ready',
      role: 'current',
      startSlot: 0,
      characterId: 'pengko',
      score: 0,
      turn: 0,
    },
  ]);
  const matchUrl = `${base}/api/matches/${id}`;
  assert.equal((await fetch(matchUrl, { headers: { cookie } })).status, 409);
  assert.equal((await fetch(`${matchUrl}/start`, { method: 'POST' })).status, 404);
  assert.equal(
    (await fetch(`${matchUrl}/start`, { method: 'POST', headers: { cookie } })).status,
    200,
  );
  assert.equal(
    (await (await fetch(matchUrl, { headers: { cookie } })).json()).game.status,
    'playing',
  );
});

test(
  'guest upload/start, ownership, invalid origin, stop and cleanup',
  { timeout: 20000 },
  async (t) => {
    const { server, close } = createGameServer();
    await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
    t.after(close);
    const base = `http://127.0.0.1:${server.address().port}`;
    const response = await fetch(base + '/api/maps');
    const cookie = response.headers.get('set-cookie').split(';')[0];
    const maps = (await response.json()).maps;
    const source = await (await fetch(base + '/api/example')).text();
    const invalid = await fetch(base + '/api/matches', {
      method: 'POST',
      headers: { Origin: 'null', 'Content-Type': 'application/json' },
      body: '{}',
    });
    assert.equal(invalid.status, 403);
    for (const startSlot of [-1, 4, 1.5, '1', null]) {
      const badSlot = await fetch(base + '/api/matches', {
        method: 'POST',
        headers: { cookie, 'Content-Type': 'application/json' },
        body: JSON.stringify({
          source,
          mapId: maps[0].id,
          dummyCount: 1,
          blackMatter: false,
          destroyWalls: false,
          startSlot,
        }),
      });
      assert.equal(badSlot.status, 400);
    }
    for (const characterId of ['kobi', 'unknown', null]) {
      const badCharacter = await fetch(base + '/api/matches', {
        method: 'POST',
        headers: { cookie, 'Content-Type': 'application/json' },
        body: JSON.stringify({
          source,
          mapId: maps[0].id,
          dummyCount: 1,
          blackMatter: false,
          destroyWalls: false,
          characterId,
        }),
      });
      assert.equal(badCharacter.status, 400);
    }
    const created = await fetch(base + '/api/matches', {
      method: 'POST',
      headers: { cookie, 'Content-Type': 'application/json' },
      body: JSON.stringify({
        source,
        characterId: 'lumi',
        startSlot: 3,
        mapId: maps[0].id,
        dummyCount: 1,
        blackMatter: false,
        destroyWalls: false,
      }),
    });
    assert.equal(created.status, 201);
    const { id } = await created.json();
    const forbidden = await fetch(base + '/api/matches/' + id);
    assert.equal(forbidden.status, 404);
    const own = await fetch(base + '/api/matches/' + id, { headers: { cookie } });
    assert.equal(own.status, 200);
    const players = (await own.json()).game.players;
    assert.equal(players.length, 2);
    assert.equal(players[0].startSlot, 3);
    assert.equal(players[1].startSlot, 0);
    assert.deepEqual(
      players.map((p) => p.characterId),
      ['lumi', 'kobi'],
    );
    const duplicate = await fetch(base + '/api/matches', {
      method: 'POST',
      headers: { cookie, 'Content-Type': 'application/json' },
      body: JSON.stringify({
        source,
        mapId: maps[0].id,
        dummyCount: 0,
        blackMatter: false,
        destroyWalls: false,
      }),
    });
    assert.equal(duplicate.status, 409);
    const stopped = await fetch(base + '/api/matches/' + id, {
      method: 'DELETE',
      headers: { cookie },
    });
    assert.equal(stopped.status, 200);
    const after = await (await fetch(base + '/api/matches/' + id, { headers: { cookie } })).json();
    assert.equal(after.game.status, 'finished');
    assert.equal(after.game.reason, 'user-stopped');
  },
);
