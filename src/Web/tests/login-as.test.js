import test from 'node:test';
import assert from 'node:assert/strict';
import { ref } from 'vue';
import { LoginAsBanner, LoginAsDialog, START_URL, STOP_URL, bannerText, clock, createLoginAs, requestLoginAs, roleLabel, startErrorMessage } from '../src/loginAs.js';

function harness(responses = {}) {
  const calls = [];
  const fetchImpl = async (url, options = {}) => {
    calls.push({ url, method: options.method || 'GET', auth: options.headers?.Authorization, body: options.body });
    const r = responses[url] ?? { status: 200, body: {} };
    return { ok: r.status >= 200 && r.status < 300, status: r.status, json: async () => r.body };
  };
  const state = {
    token: ref('admin-token'), principal: ref({ id: 'a1', role: 'Admin', tenants: [] }), tenant: ref('t-admin'), page: ref('accounts'),
    signInOnly: ref(false), sessionNotice: ref('stale'), watched: [], extended: 0, navigated: []
  };
  const loginAs = createLoginAs({
    ...state, fetchImpl,
    navigate: id => state.navigated.push(id),
    beginSessionWatch: body => state.watched.push(body),
    extendSession: async () => { state.extended++; }
  });
  return { calls, state, loginAs };
}
const startBody = { session: { accessToken: 'imp-token', expiresIn: 1800 }, target: { id: 'c1', username: 'alice', role: 'Customer' }, administrator: { id: 'a1', username: 'boss' } };
const meOf = { id: 'c1', role: 'Customer', tenants: ['acme'], signInOnly: false };

test('login-as helpers: labels, banner text, clock and error messages', () => {
  assert.equal(roleLabel('Reseller', 'vi'), 'đại lý');
  assert.equal(roleLabel('Customer', 'en'), 'customer');
  assert.match(bannerText({ username: 'alice', role: 'Customer' }, 'vi'), /^Bạn đang đăng nhập với tư cách alice \(khách hàng\)/);
  assert.match(bannerText({ username: 'bob', role: 'Reseller' }, 'en'), /^You are signed in as bob \(reseller\)/);
  assert.equal(clock(1799.4), '29:59');
  assert.equal(clock(-5), '00:00');
  for (const lang of ['vi', 'en']) {
    const messages = [startErrorMessage(401, null, lang), startErrorMessage(403, 'mfa_required', lang), startErrorMessage(403, null, lang), startErrorMessage(429, null, lang), startErrorMessage(500, null, lang)];
    assert.equal(new Set(messages).size, 5);
  }
});

test('requestLoginAs posts the target and the fresh code with the administrator token only', async () => {
  const { calls } = harness();
  const fetchImpl = async (url, options) => { calls.push({ url, method: options.method, auth: options.headers.Authorization, body: JSON.parse(options.body) }); return { ok: false, status: 403, json: async () => ({ code: 'mfa_required' }) }; };
  const result = await requestLoginAs({ token: 'admin-token', accountId: 'c1', code: '123456', fetchImpl });
  assert.deepEqual(result, { ok: false, status: 403, body: { code: 'mfa_required' } });
  assert.deepEqual(calls[0], { url: START_URL, method: 'POST', auth: 'Bearer admin-token', body: { targetAccountId: 'c1', totpCode: '123456' } });
});

test('requestLoginAs sends the administrator password instead of a code while MFA is hidden', async () => {
  let sent;
  const fetchImpl = async (url, init) => { sent = JSON.parse(init.body); return { ok: true, status: 200, json: async () => ({}) }; };
  await requestLoginAs({ token: 'admin-token', accountId: 'c1', password: 'pw', fetchImpl });
  assert.deepEqual(sent, { targetAccountId: 'c1', adminPassword: 'pw' });
  assert.match(startErrorMessage(403, 'password_required', 'vi'), /Mật khẩu/);
});

test('only an administrator can open the dialog, and not while already impersonating', async () => {
  const h = harness({ '/api/v1/auth/me': { status: 200, body: meOf } });
  h.state.principal.value = { id: 'c', role: 'Customer', tenants: [] };
  h.loginAs.open({ accountId: 'c1', username: 'alice' });
  assert.equal(h.loginAs.target.value, null);
  h.state.principal.value = { id: 'a1', role: 'Admin', tenants: [] };
  h.loginAs.open({ accountId: 'c1', username: 'alice' });
  assert.deepEqual(h.loginAs.target.value, { accountId: 'c1', username: 'alice', role: 'Customer' });
  h.loginAs.open({ accountId: 'r1', username: 'agent', role: 'Reseller' });
  assert.equal(h.loginAs.target.value.role, 'Reseller');
  await h.loginAs.started(startBody);
  h.loginAs.open({ accountId: 'c2', username: 'other' });
  assert.equal(h.loginAs.target.value, null, 'dialog opened while impersonating');
});

test('start swaps to the target session; exit restores the administrator and ends the server session', async () => {
  const h = harness({ '/api/v1/auth/me': { status: 200, body: meOf }, [STOP_URL]: { status: 204, body: null } });
  h.loginAs.open({ accountId: 'c1', username: 'alice' });
  await h.loginAs.started(startBody);
  assert.equal(h.state.token.value, 'imp-token');
  assert.deepEqual(h.state.principal.value, meOf);
  assert.equal(h.state.tenant.value, 'acme');
  assert.equal(h.loginAs.target.value, null);
  assert.deepEqual(h.loginAs.impersonation.value, { username: 'alice', role: 'Customer' });
  assert.equal(h.state.watched[0], startBody.session);
  assert.equal(h.state.sessionNotice.value, '');
  assert.equal(h.calls[0].auth, 'Bearer imp-token');
  await h.loginAs.exit();
  assert.equal(h.state.token.value, 'admin-token');
  assert.equal(h.state.principal.value.role, 'Admin');
  assert.equal(h.state.tenant.value, 't-admin');
  assert.equal(h.loginAs.impersonation.value, null);
  assert.deepEqual(h.state.navigated, ['home', 'accounts']);
  const stop = h.calls.find(c => c.url === STOP_URL);
  assert.equal(stop.method, 'POST');
  assert.equal(stop.auth, 'Bearer imp-token', 'stop must use the impersonation token, never the administrator token');
  assert.equal(h.state.extended, 1);
  await h.loginAs.exit();
  assert.equal(h.calls.filter(c => c.url === STOP_URL).length, 1, 'a second exit must do nothing');
});

test('a failed start never swaps tokens and ends the session it just created', async () => {
  const h = harness({ '/api/v1/auth/me': { status: 500, body: null }, [STOP_URL]: { status: 204, body: null } });
  await assert.rejects(h.loginAs.started(startBody));
  assert.equal(h.state.token.value, 'admin-token');
  assert.equal(h.loginAs.impersonation.value, null);
  assert.equal(h.calls.find(c => c.url === STOP_URL)?.auth, 'Bearer imp-token');
  await assert.rejects(h.loginAs.started({ session: {} }));
});

test('exit still restores the administrator when the stop request fails', async () => {
  const calls = [];
  const state = { token: ref('admin-token'), principal: ref({ role: 'Admin', tenants: [] }), tenant: ref(''), page: ref('resellers'), signInOnly: ref(false), sessionNotice: ref('') };
  const fetchImpl = async url => {
    calls.push(url);
    if (url === STOP_URL) throw new Error('offline');
    return { ok: true, status: 200, json: async () => meOf };
  };
  const loginAs = createLoginAs({ ...state, fetchImpl, navigate() {}, beginSessionWatch() {}, extendSession: async () => {} });
  await loginAs.started(startBody);
  assert.equal(state.token.value, 'imp-token');
  await loginAs.exit();
  assert.equal(state.token.value, 'admin-token');
  assert.equal(loginAs.impersonation.value, null);
  assert.ok(calls.includes(STOP_URL));
});

test('dialog and banner templates: step-up code, rules, exit button, no stored token', () => {
  const dialog = LoginAsDialog.template;
  assert.match(dialog, /data-dialog="login-as"/);
  assert.match(dialog, /autocomplete="one-time-code"/);
  assert.match(dialog, /data-action="confirm-login-as" :disabled="busy\|\|!valid"/);
  assert.match(dialog, /30 phút/);
  assert.match(dialog, /ghi nhật ký/);
  const banner = LoginAsBanner.template;
  assert.match(banner, /data-role="login-as-banner"/);
  assert.match(banner, /data-action="exit-login-as"/);
  assert.match(banner, /\{\{lang==='vi'\?'Thoát':'Exit'\}\}<span class="login-as-back"> · \{\{lang==='vi'\?'Trở lại quản trị viên':'Back to administrator'\}\}<\/span><\/button>/);
});

test('the banner is shown at the top of every page, not inside one page section', async () => {
  const { readFileSync } = await import('node:fs');
  const main = readFileSync(new URL('../src/main.js', import.meta.url), 'utf8');
  const tag = '<LoginAsBanner v-if="impersonation"';
  assert.equal(main.split(tag).length - 1, 1, 'rendered exactly once');
  const at = main.indexOf(tag);
  // It opens the page content (before the title and every page section) ...
  assert.ok(main.slice(main.lastIndexOf('<div class="panel-content">', at), at).replace('<div class="panel-content">', '') === '');
  assert.ok(at < main.indexOf('<h1>{{navGroups'), 'before the page title');
  assert.ok(at < main.indexOf("<section v-if=\"page==='audit'"), 'before the first page section');
  // ... and its exit handler is the same one that restores the administrator.
  assert.match(main.slice(at, at + 200), /@exit="exitLoginAs"/);
});

test('the module never persists a token', async () => {
  const { readFileSync } = await import('node:fs');
  const src = readFileSync(new URL('../src/loginAs.js', import.meta.url), 'utf8');
  assert.doesNotMatch(src, /localStorage|sessionStorage|document\.cookie/);
});
