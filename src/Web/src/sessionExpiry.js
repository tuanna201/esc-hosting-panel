// Pure helpers for session expiry handling, kept free of Vue and the DOM so they can be tested.
export const WARN_MS = 120000;
export const ACTIVITY_THROTTLE_MS = 5000;
const EXTEND_MIN_GAP_MS = 20000;

// Requests whose 401 means "wrong credentials", not "the session ended".
const CREDENTIAL_ENDPOINTS = ['/api/v1/auth/login', '/api/v1/auth/reset-password', '/api/v1/auth/forgot-password', '/api/v1/auth/change-password', '/api/v1/auth/mfa/', '/api/v1/auth/device/resume', '/api/v1/auth/logout'];

// The server sends durations relative to its own clock; converting with the local clock avoids skew problems.
export function parseSession(body, nowMs) {
  const expiresIn = Number(body?.expiresIn);
  if (!Number.isFinite(expiresIn) || expiresIn <= 0) return null;
  const expiresAt = nowMs + expiresIn * 1000;
  const span = Date.parse(body.maxExpiresUtc) - Date.parse(body.expiresUtc);
  const maxAt = Number.isFinite(span) ? expiresAt + Math.max(0, span) : expiresAt;
  return { expiresAt, maxAt, canExtend: body.canExtend !== false && maxAt > expiresAt };
}

export function sessionPhase(nowMs, expiresAt, warnMs = WARN_MS) {
  if (!Number.isFinite(expiresAt)) return 'none';
  if (nowMs >= expiresAt) return 'expired';
  return expiresAt - nowMs <= warnMs ? 'warning' : 'active';
}

export function remainingSeconds(nowMs, expiresAt) {
  return Math.max(0, Math.ceil((expiresAt - nowMs) / 1000));
}

export function isSessionFailure(url, status, sentAuthorization, currentToken) {
  if (status !== 401 || !currentToken || sentAuthorization !== 'Bearer ' + currentToken) return false;
  return !CREDENTIAL_ENDPOINTS.some(prefix => String(url).startsWith(prefix));
}

// Extend while the user is active: once half of the idle window is gone, and there was activity since the last extension.
export function shouldAutoExtend({ now, expiresAt, maxAt, idleMs, lastActivity, lastExtend }) {
  if (!Number.isFinite(expiresAt) || now >= expiresAt || expiresAt >= maxAt) return false;
  if (now - lastExtend < EXTEND_MIN_GAP_MS || lastActivity <= lastExtend) return false;
  return expiresAt - now <= idleMs / 2;
}

// Schedules the warning and the expiry for one session. timers are injectable for tests.
export function createSessionWatcher({ now = Date.now, setTimer = setTimeout, clearTimer = clearTimeout, warnMs = WARN_MS, onWarn, onExpire }) {
  let warnTimer = null, expireTimer = null, expiresAt = NaN, state = 'none';
  const clear = () => { if (warnTimer !== null) clearTimer(warnTimer); if (expireTimer !== null) clearTimer(expireTimer); warnTimer = expireTimer = null; };
  function evaluate() {
    const phase = sessionPhase(now(), expiresAt, warnMs);
    if (phase === state || phase === 'none') return phase;
    state = phase;
    if (phase === 'expired') { clear(); onExpire?.(); }
    else if (phase === 'warning') onWarn?.(expiresAt);
    return phase;
  }
  function schedule() {
    clear();
    const t = now();
    const untilWarn = expiresAt - warnMs - t;
    if (untilWarn > 0) warnTimer = setTimer(evaluate, untilWarn);
    expireTimer = setTimer(evaluate, Math.max(0, expiresAt - t));
  }
  return {
    start(at) { clear(); expiresAt = at; state = 'none'; evaluate(); if (state !== 'expired') schedule(); },
    // Browsers throttle timers in background tabs; call this when the tab becomes visible again.
    check() { return evaluate(); },
    stop() { clear(); expiresAt = NaN; state = 'none'; },
    get phase() { return state; }
  };
}
