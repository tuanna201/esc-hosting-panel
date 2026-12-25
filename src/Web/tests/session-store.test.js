import test from 'node:test';
import assert from 'node:assert/strict';
import { SESSION_KEY, saveSession, loadSession, clearSession, restoreSession } from '../src/sessionStore.js';

const TOKEN = 'a'.repeat(40);
const memory = () => { const m = new Map(); return { getItem: k => m.has(k) ? m.get(k) : null, setItem: (k, v) => m.set(k, String(v)), removeItem: k => m.delete(k), m }; };
const reply = (status, body) => ({ status, ok: status >= 200 && status < 300, json: async () => body });

test('save, load and clear round-trip; junk values are ignored', () => {
  const s = memory();
  assert.equal(loadSession(s), '');
  saveSession(TOKEN, s);
  assert.equal(s.m.get(SESSION_KEY), TOKEN);
  assert.equal(loadSession(s), TOKEN);
  saveSession('short', s); saveSession(null, s);
  assert.equal(loadSession(s), TOKEN);
  clearSession(s);
  assert.equal(loadSession(s), '');
});

test('blocked or throwing storage never throws', async () => {
  const bad = { getItem() { throw new Error('denied'); }, setItem() { throw new Error('denied'); }, removeItem() { throw new Error('denied'); } };
  assert.doesNotThrow(() => { saveSession(TOKEN, bad); clearSession(bad); });
  assert.equal(loadSession(bad), '');
  assert.deepEqual(await restoreSession({ impl: bad, fetchImpl: async () => { throw new Error('unused'); } }), { state: 'none' });
});

test('restore asks the server (extend, then me) and returns the session', async () => {
  const s = memory(); saveSession(TOKEN, s);
  const calls = [];
  const r = await restoreSession({ impl: s, fetchImpl: async (url, o) => {
    calls.push([url, o.method || 'GET', o.headers.Authorization]);
    return url.endsWith('/extend') ? reply(200, { expiresIn: 1800 }) : reply(200, { id: 'u1', role: 'Customer', tenants: ['t'] });
  } });
  assert.equal(r.state, 'ok'); assert.equal(r.token, TOKEN); assert.equal(r.user.id, 'u1'); assert.equal(r.body.expiresIn, 1800);
  assert.deepEqual(calls.map(c => c[0]), ['/api/v1/auth/session/extend', '/api/v1/auth/me']);
  assert.ok(calls.every(c => c[2] === 'Bearer ' + TOKEN));
});

test('a session the server rejects is forgotten', async () => {
  for (const status of [401, 403]) {
    const s = memory(); saveSession(TOKEN, s);
    assert.equal((await restoreSession({ impl: s, fetchImpl: async () => reply(status) })).state, 'rejected');
    assert.equal(loadSession(s), '');
  }
});

test('a network or server failure keeps the token for the next reload', async () => {
  const s = memory(); saveSession(TOKEN, s);
  assert.equal((await restoreSession({ impl: s, fetchImpl: async () => { throw new TypeError('offline'); } })).state, 'unavailable');
  assert.equal((await restoreSession({ impl: s, fetchImpl: async () => reply(503) })).state, 'unavailable');
  assert.equal(loadSession(s), TOKEN);
});

test('nothing stored means no request', async () => {
  const r = await restoreSession({ impl: memory(), fetchImpl: async () => { throw new Error('must not be called'); } });
  assert.deepEqual(r, { state: 'none' });
});
