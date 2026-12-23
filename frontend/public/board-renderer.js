import { drawDirectionalCharacter } from './character-renderer.js';
import { drawCoin, drawCoinPickup } from './coin-renderer.js';
export const colors = ['#b6f36e', '#72bcff', '#ffac86', '#c5a2ff'];
const itemIcons = ['👟', '🔨', '💵', '🎲'];

function roundRect(ctx, x, y, w, h, r, fill) {
  ctx.fillStyle = fill;
  ctx.beginPath();
  ctx.roundRect(x, y, w, h, r);
  ctx.fill();
}

export function drawGameBoard(canvas, game, now) {
  const ctx = canvas.getContext('2d');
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

  for (let y = 0; y < game.rows; y++)
    for (let x = 0; x < game.columns; x++) {
      const px = pad + x * cell,
        py = pad + y * cell,
        index = y * game.columns + x,
        tile = game.tiles[index];
      roundRect(ctx, px + 1, py + 1, cell - 2, cell - 2, 4, (x + y) % 2 ? '#c7d3bf' : '#b7cbb0');
      if (tile === -1) {
        roundRect(ctx, px + 5, py + 8, cell - 10, cell - 12, 5, '#334759');
        roundRect(ctx, px + 5, py + 5, cell - 10, cell - 15, 5, '#4b6577');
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
        roundRect(ctx, px + 11, py + 11, 42, 42, 10, '#285646');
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
