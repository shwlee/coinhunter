import test from 'node:test';
import { syncShared } from '../scripts/sync-shared.js';

test('standalone packages ship the current shared rules and browser assets', () =>
  syncShared({ check: true }));
