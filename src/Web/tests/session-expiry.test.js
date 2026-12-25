import test from 'node:test';
import assert from 'node:assert/strict';
import { createSessionWatcher, isSessionFailure, parseSession, remainingSeconds, sessionPhase, shouldAutoExtend } from '../src/sessionExpiry.js';

function fakeClock() {
  let t = 1_000_000, nextId = 1; const timers = new Map();
  return {
    now: () => t,
    setTimer: (fn, ms) => { const id = nextId++; timers.set(id, { fn, at: t + ms }); return id; },
    clearTimer: id => timers.delete(id),
    advance(ms) {
      const target = t + ms;
      for (;;) {
        const due = [...timers.entries()].filter(([, v]) => v.at <= target).sort((a, b) => a[1].at - b[1].at)[0];
        if (!due) break;
        timers.delete(due[0]); t = Math.max(t, due[1].at); due[1].fn();
      }
      t = target;
    },
    get pending() { return timers.size; }
  };
}

test('parseSession uses relative seconds and keeps the hard cap distance', () => {
  const s = parseSession({ expiresIn: 1800, expiresUtc: '2026-01-01T08:30:00Z', maxExpiresUtc: '2026-01-01T20:00:00Z', canExtend: true }, 5000);
  assert.equal(s.expiresAt, 5000 + 1800_000);
  assert.equal(s.maxAt, s.expiresAt + 11.5 * 3600_000);
  assert.equal(s.canExtend, true);
  assert.equal(parseSession({ expiresIn: 0 }, 0), null);
  assert.equal(parseSession({}, 0), null);
  assert.equal(parseSession({ expiresIn: 60, expiresUtc: 'x', maxExpiresUtc: 'y' }, 0).canExtend, false);
  assert.equal(parseSession({ expiresIn: 60, expiresUtc: '2026-01-01T08:30:00Z', maxExpiresUtc: '2026-01-01T08:30:00Z', canExtend: false }, 0).canExtend, false);
});

test('sessionPhase and remainingSeconds', () => {
  assert.equal(sessionPhase(0, 600_000), 'active');
  assert.equal(sessionPhase(480_000, 600_000), 'warning');
  assert.equal(sessionPhase(600_000, 600_000), 'expired');
  assert.equal(sessionPhase(0, NaN), 'none');
  assert.equal(remainingSeconds(0, 90_500), 91);
  assert.equal(remainingSeconds(10, 5), 0);
});

test('only 401s of an authenticated request with the current token end the session', () => {
  const auth = 'Bearer abc';
  assert.equal(isSessionFailure('/api/v1/admin/accounts', 401, auth, 'abc'), true);
  assert.equal(isSessionFailure('/api/v1/auth/session/extend', 401, auth, 'abc'), true);
  assert.equal(isSessionFailure('/api/v1/admin/accounts', 403, auth, 'abc'), false);
  assert.equal(isSessionFailure('/api/v1/admin/accounts', 401, auth, 'other'), false, 'stale token must not log out a newer session');
  assert.equal(isSessionFailure('/api/v1/admin/accounts', 401, undefined, 'abc'), false);
  assert.equal(isSessionFailure('/api/v1/admin/accounts', 401, auth, ''), false);
  for (const url of ['/api/v1/auth/login', '/api/v1/auth/mfa/begin', '/api/v1/auth/reset-password', '/api/v1/auth/device/resume', '/api/v1/auth/logout'])
    assert.equal(isSessionFailure(url, 401, auth, 'abc'), false, url);
});

test('auto extend needs activity, half the window gone and room before the cap', () => {
  const base = { now: 1_000_000, idleMs: 1800_000, expiresAt: 1_000_000 + 600_000, maxAt: 1_000_000 + 9e6, lastActivity: 1_000_000 - 1000, lastExtend: 1_000_000 - 1_200_000 };
  assert.equal(shouldAutoExtend(base), true);
  assert.equal(shouldAutoExtend({ ...base, expiresAt: base.now + 1_000_000 }), false, 'more than half the window left');
  assert.equal(shouldAutoExtend({ ...base, lastActivity: base.lastExtend - 1 }), false, 'no activity since last extension');
  assert.equal(shouldAutoExtend({ ...base, lastExtend: base.now - 5000, lastActivity: base.now }), false, 'extended a moment ago');
  assert.equal(shouldAutoExtend({ ...base, maxAt: base.expiresAt }), false, 'already at the hard cap');
  assert.equal(shouldAutoExtend({ ...base, expiresAt: base.now - 1 }), false, 'already expired');
  assert.equal(shouldAutoExtend({ ...base, expiresAt: NaN }), false);
});

test('watcher warns two minutes before and expires exactly once', () => {
  const clock = fakeClock(); const events = [];
  const w = createSessionWatcher({ ...clock, onWarn: at => events.push(['warn', at]), onExpire: () => events.push(['expire']) });
  w.start(clock.now() + 600_000);
  clock.advance(479_000); assert.deepEqual(events, []);
  clock.advance(1_500); assert.equal(events.length, 1); assert.equal(events[0][0], 'warn');
  assert.equal(w.phase, 'warning');
  clock.advance(120_000); assert.deepEqual(events.map(e => e[0]), ['warn', 'expire']);
  clock.advance(10 * 60_000); assert.equal(events.length, 2);
  assert.equal(clock.pending, 0);
});

test('extending resets the schedule and clears the warning', () => {
  const clock = fakeClock(); const events = [];
  const w = createSessionWatcher({ ...clock, onWarn: () => events.push('warn'), onExpire: () => events.push('expire') });
  w.start(clock.now() + 200_000);
  clock.advance(90_000); assert.deepEqual(events, ['warn']);
  w.start(clock.now() + 1800_000); assert.equal(w.phase, 'active');
  clock.advance(1_000_000); assert.deepEqual(events, ['warn']);
  clock.advance(700_000); assert.deepEqual(events, ['warn', 'warn']);
  clock.advance(130_000); assert.deepEqual(events, ['warn', 'warn', 'expire']);
});

test('check() catches an expiry that throttled timers missed and stop() cancels everything', () => {
  const clock = fakeClock(); const events = [];
  const w = createSessionWatcher({ ...clock, onWarn: () => events.push('warn'), onExpire: () => events.push('expire') });
  w.start(clock.now() + 300_000);
  clock.advance(0);
  // Simulate a sleeping laptop: the clock jumps without timers firing.
  const t0 = clock.now; let skew = 0;
  const jumpy = createSessionWatcher({ now: () => t0() + skew, setTimer: () => 1, clearTimer: () => {}, onWarn: () => events.push('warn2'), onExpire: () => events.push('expire2') });
  jumpy.start(t0() + 300_000);
  skew = 400_000; assert.equal(jumpy.check(), 'expired'); assert.equal(jumpy.check(), 'expired');
  assert.deepEqual(events.filter(e => e.endsWith('2')), ['expire2']);
  w.stop(); assert.equal(clock.pending, 0); clock.advance(1e7);
  assert.deepEqual(events.filter(e => !e.endsWith('2')), []);
  const already = createSessionWatcher({ ...clock, onExpire: () => events.push('late') });
  already.start(clock.now() - 1); assert.ok(events.includes('late')); assert.equal(clock.pending, 0);
});
