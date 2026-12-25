// Keeps the access token of a normal sign-in in sessionStorage so that a page reload (pull-to-refresh on a phone,
// the browser discarding and restoring a background tab) does not sign the user out.
// - sessionStorage is per tab and is cleared when the tab is closed; nothing is written to localStorage.
// - The server stays the authority: the stored token is only used after /auth/session/extend accepts it, so the idle
//   window, the hard maximum, revocation and disabled accounts all still apply.
// - Login-as (impersonation) tokens are never stored: a reload returns to the administrator session.
export const SESSION_KEY = 'esc.session';

function storage(impl) {
  try { return impl ?? globalThis.sessionStorage ?? null; } catch { return null; }
}

export function saveSession(token, impl) {
  const s = storage(impl);
  if (!s || typeof token !== 'string' || token.length < 20) return;
  try { s.setItem(SESSION_KEY, token); } catch { /* storage full or blocked: the user just signs in again after a reload */ }
}

export function loadSession(impl) {
  const s = storage(impl);
  if (!s) return '';
  try { const v = s.getItem(SESSION_KEY); return typeof v === 'string' && v.length >= 20 ? v : ''; } catch { return ''; }
}

export function clearSession(impl) {
  const s = storage(impl);
  if (!s) return;
  try { s.removeItem(SESSION_KEY); } catch { /* ignore */ }
}

// Reopens a stored session. Returns {body, user} when the server still accepts the token, otherwise null (and forgets it).
// A network failure keeps the stored token so a flaky mobile connection does not lose the session.
export async function restoreSession({ fetchImpl = globalThis.fetch, impl } = {}) {
  const stored = loadSession(impl);
  if (!stored) return { state: 'none' };
  const headers = { Authorization: 'Bearer ' + stored };
  try {
    const extended = await fetchImpl('/api/v1/auth/session/extend', { method: 'POST', headers, cache: 'no-store' });
    if (extended.status === 401 || extended.status === 403) { clearSession(impl); return { state: 'rejected' }; }
    if (!extended.ok) return { state: 'unavailable' };
    const body = await extended.json();
    const me = await fetchImpl('/api/v1/auth/me', { headers, cache: 'no-store' });
    if (me.status === 401 || me.status === 403) { clearSession(impl); return { state: 'rejected' }; }
    if (!me.ok) return { state: 'unavailable' };
    return { state: 'ok', token: stored, body, user: await me.json() };
  } catch { return { state: 'unavailable' }; }
}
