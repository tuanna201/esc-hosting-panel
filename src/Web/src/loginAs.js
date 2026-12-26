import { computed, onMounted, onUnmounted, ref } from 'vue';

// "Log in as customer/reseller" (administrator impersonation). The server creates a separate, short, non-extendable
// session that belongs to the target account; here we only swap the in-memory token and keep the administrator's
// token so "Thoát" can switch back. Nothing is written to storage, so a page reload returns to the administrator.
export const START_URL = '/api/v1/auth/impersonation/start';
export const STOP_URL = '/api/v1/auth/impersonation/stop';

export function startErrorMessage(status, code, lang) {
  const vi = lang === 'vi';
  if (status === 401) return vi ? 'Phiên quản trị đã hết hạn. Vui lòng đăng nhập lại.' : 'Your administrator session has ended. Please sign in again.';
  if (status === 429) return vi ? 'Quá nhiều lần thử. Hãy đợi vài phút rồi thử lại.' : 'Too many attempts. Wait a few minutes and try again.';
  if (status === 403 && code === 'password_required')
    return vi ? 'Mật khẩu quản trị không đúng.' : 'Your administrator password is wrong.';
  if (status === 403 && code === 'mfa_required')
    return vi ? 'Mã xác thực không đúng, đã được dùng, hoặc tài khoản của bạn chưa bật xác thực hai bước. Đợi mã mới (30 giây) rồi thử lại.' : 'The code is wrong, already used, or your account has no two-step verification. Wait for the next code (30 seconds) and try again.';
  if (status === 403) return vi ? 'Không thể đăng nhập là tài khoản này. Chỉ Quản trị viên được dùng và chỉ với khách hàng/đại lý đang hoạt động.' : 'You cannot log in as this account. Only administrators can, and only as active customers or resellers.';
  return vi ? 'Không thể bắt đầu phiên. Vui lòng thử lại.' : 'The session could not be started. Please try again.';
}

export function roleLabel(role, lang) {
  const vi = lang === 'vi';
  return role === 'Reseller' ? (vi ? 'đại lý' : 'reseller') : (vi ? 'khách hàng' : 'customer');
}

export function bannerText(info, lang) {
  const who = info?.username || '';
  return lang === 'vi'
    ? `Bạn đang đăng nhập với tư cách ${who} (${roleLabel(info?.role, lang)}). Mọi thay đổi được ghi nhật ký kèm tên quản trị viên của bạn.`
    : `You are signed in as ${who} (${roleLabel(info?.role, lang)}). Every change is logged with your administrator name.`;
}

export function clock(seconds) {
  const s = Math.max(0, Math.floor(seconds));
  return String(Math.floor(s / 60)).padStart(2, '0') + ':' + String(s % 60).padStart(2, '0');
}

// Calls the start endpoint with the administrator's token and a fresh authenticator code.
export async function requestLoginAs({ token, accountId, code, password, fetchImpl = globalThis.fetch }) {
  const response = await fetchImpl(START_URL, {
    method: 'POST', cache: 'no-store',
    headers: { Authorization: 'Bearer ' + token, 'Content-Type': 'application/json' },
    body: JSON.stringify(password !== undefined && password !== null ? { targetAccountId: accountId, adminPassword: password } : { targetAccountId: accountId, totpCode: code })
  });
  let body = null;
  try { body = await response.json(); } catch { /* empty or non-JSON body */ }
  return { ok: response.ok, status: response.status, body };
}

// Holds the administrator's session while the impersonation session is in use.
export function createLoginAs({ token, principal, tenant, page, signInOnly, sessionNotice, navigate, beginSessionWatch, extendSession, fetchImpl = globalThis.fetch }) {
  const target = ref(null), impersonation = ref(null);
  let stash = null;
  function open(row) {
    if (impersonation.value || principal.value?.role !== 'Admin' || !row?.accountId) return;
    target.value = { accountId: row.accountId, username: row.username, role: row.role || 'Customer' };
  }
  function cancel() { target.value = null; }
  async function started(body) {
    const next = body?.session?.accessToken;
    if (!next || impersonation.value) throw new Error('Invalid login-as response.');
    let user;
    try {
      const me = await fetchImpl('/api/v1/auth/me', { headers: { Authorization: 'Bearer ' + next }, cache: 'no-store' });
      if (!me.ok) throw new Error('HTTP ' + me.status);
      user = await me.json();
    } catch (error) {
      try { await fetchImpl(STOP_URL, { method: 'POST', headers: { Authorization: 'Bearer ' + next }, cache: 'no-store' }); } catch { /* ends by itself */ }
      throw error;
    }
    stash = { token: token.value, principal: principal.value, tenant: tenant.value, page: page.value, signInOnly: signInOnly.value };
    impersonation.value = { username: body.target?.username || user.id, role: body.target?.role || user.role };
    target.value = null;
    token.value = next; principal.value = user; signInOnly.value = user.signInOnly === true; tenant.value = user.tenants?.[0] || '';
    sessionNotice.value = '';
    beginSessionWatch(body.session);
    navigate('home');
  }
  // "Thoát", the end of the 30 minutes or a refused request: back to the administrator, then end the server session.
  async function exit() {
    if (!stash || !impersonation.value) return;
    const impersonationToken = token.value, back = stash;
    stash = null; impersonation.value = null;
    token.value = back.token; principal.value = back.principal; signInOnly.value = back.signInOnly; tenant.value = back.tenant;
    sessionNotice.value = '';
    navigate(back.page);
    try { await fetchImpl(STOP_URL, { method: 'POST', headers: { Authorization: 'Bearer ' + impersonationToken }, cache: 'no-store' }); } catch { /* the server also ends it with the administrator session */ }
    await extendSession();
  }
  return { target, impersonation, open, cancel, started, exit };
}

export const LoginAsDialog = {
  props: { token: String, lang: String, target: Object, finish: Function, mfaDisabled: Boolean },
  emits: ['cancel'],
  setup(props, { emit }) {
    const code = ref(''), password = ref(''), busy = ref(false), error = ref('');
    const t = (vi, en) => props.lang === 'vi' ? vi : en;
    const valid = computed(() => props.mfaDisabled ? password.value.length > 0 : /^\d{6}$/.test(code.value));
    async function submit() {
      if (busy.value || !valid.value) return;
      busy.value = true; error.value = '';
      try {
        const result = await requestLoginAs(props.mfaDisabled ? { token: props.token, accountId: props.target.accountId, password: password.value } : { token: props.token, accountId: props.target.accountId, code: code.value });
        code.value = ''; password.value = '';
        if (!result.ok) { error.value = startErrorMessage(result.status, result.body?.code, props.lang); return; }
        await props.finish(result.body);
      } catch { error.value = startErrorMessage(0, null, props.lang); }
      finally { busy.value = false; }
    }
    return { code, password, busy, error, valid, submit, t, roleLabel, emit };
  },
  template: `<div class="plesk-drawer-backdrop" data-dialog="login-as" @click.self="emit('cancel')"><form class="plesk-drawer onboarding-step" role="alertdialog" aria-labelledby="login-as-title" @submit.prevent="submit" @keydown.esc="emit('cancel')">
  <h3 id="login-as-title">{{t('Đăng nhập là','Log in as')}} {{roleLabel(target.role,lang)}}: {{target.username}}</h3>
  <ul class="login-as-rules">
   <li>{{t('Phiên kéo dài tối đa 30 phút và không thể gia hạn.','The session lasts at most 30 minutes and cannot be extended.')}}</li>
   <li>{{t('Không thể đổi mật khẩu, xác thực hai bước hay thông tin đăng nhập của tài khoản này.','You cannot change this account’s password, two-step verification or sign-in details.')}}</li>
   <li>{{t('Mọi thay đổi được ghi nhật ký kèm tên quản trị viên của bạn.','Every change is logged with your administrator name.')}}</li>
  </ul>
  <label v-if="mfaDisabled">{{t('Mật khẩu quản trị của bạn (xác nhận lại)','Your administrator password (confirm again)')}}
   <input type="password" v-model="password" autocomplete="current-password" required autofocus data-field="login-as-password"></label>
  <label v-else>{{t('Mã xác thực 6 số của bạn (xác nhận lại)','Your 6-digit authenticator code (confirm again)')}}
   <input v-model.trim="code" inputmode="numeric" autocomplete="one-time-code" maxlength="6" pattern="[0-9]{6}" required autofocus data-field="login-as-code"></label>
  <p v-if="error" role="alert" data-role="login-as-error">{{error}}</p>
  <div class="actions"><button type="submit" data-action="confirm-login-as" :disabled="busy||!valid">{{busy?t('Đang xử lý…','Working…'):t('Đăng nhập','Log in')}}</button>
   <button type="button" class="language" data-action="cancel-login-as" @click="emit('cancel')">{{t('Hủy','Cancel')}}</button></div>
 </form></div>`
};

export const LoginAsBanner = {
  props: { info: Object, lang: String, expiresAt: Number },
  emits: ['exit'],
  setup(props, { emit }) {
    const now = ref(Date.now());
    let timer = null;
    onMounted(() => { timer = setInterval(() => { now.value = Date.now(); }, 1000); });
    onUnmounted(() => { if (timer) clearInterval(timer); });
    const left = computed(() => props.expiresAt > 0 ? clock((props.expiresAt - now.value) / 1000) : '');
    return { left, bannerText, emit };
  },
  template: `<div class="login-as-banner" role="status" data-role="login-as-banner"><span>{{bannerText(info,lang)}}<strong v-if="left"> {{lang==='vi'?'Còn':'Left'}} {{left}}</strong></span>
  <button type="button" data-action="exit-login-as" @click="emit('exit')">{{lang==='vi'?'Thoát':'Exit'}}<span class="login-as-back"> · {{lang==='vi'?'Trở lại quản trị viên':'Back to administrator'}}</span></button></div>`
};
