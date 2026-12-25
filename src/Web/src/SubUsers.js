import { onMounted, onUnmounted, ref, watch } from 'vue';

export const LEVELS = { readonly: ['Chỉ xem', 'View only'], manager: ['Quản lý (không quản lý người dùng phụ)', 'Manager (cannot manage sub-users)'] };
export const levelLabel = (level, lang) => (LEVELS[level] || [level, level])[lang === 'vi' ? 0 : 1];

const ERRORS = {
 403: ['Chỉ chủ tài khoản mới quản lý được người dùng phụ.', 'Only the account owner can manage sub-users.'],
 409: ['Tên đăng nhập đã tồn tại hoặc đã đủ 10 người dùng phụ.', 'That username exists or the limit of 10 sub-users is reached.'],
 400: ['Tên đăng nhập 3-64 ký tự (chữ thường, số, . _ -), mật khẩu tối thiểu 12 ký tự.', 'Username 3-64 chars (lowercase, digits, . _ -), password at least 12 characters.']
};
export const subUserErrorText = (status, lang) => (ERRORS[status] || ['Không thực hiện được.', 'Could not complete the request.'])[lang === 'vi' ? 0 : 1];

// Customer account page section: extra logins for the same customer. Passwords live only in local refs and are cleared after use.
export default {
 props: ['token', 'tenant', 'lang'],
 setup(props) {
  const rows = ref([]), error = ref(''), busy = ref(false), username = ref(''), password = ref(''), level = ref('readonly'), resetFor = ref(''), resetPassword = ref('');
  const t = (vi, en) => props.lang === 'vi' ? vi : en;
  const controller = new AbortController();
  onUnmounted(() => { controller.abort(); password.value = ''; resetPassword.value = ''; });
  const base = () => '/api/v1/tenants/' + encodeURIComponent(props.tenant) + '/sub-users';
  const headers = () => ({ Authorization: 'Bearer ' + props.token, 'Content-Type': 'application/json' });
  async function load() {
   if (!props.tenant) { rows.value = []; return; }
   try {
    const r = await fetch(base(), { headers: headers(), cache: 'no-store', signal: controller.signal });
    if (!r.ok) { rows.value = []; error.value = r.status === 403 ? '' : subUserErrorText(r.status, props.lang); denied.value = r.status === 403; return; }
    denied.value = false; rows.value = await r.json(); error.value = '';
   } catch (e) { if (e?.name !== 'AbortError') error.value = subUserErrorText(0, props.lang); }
  }
  const denied = ref(false);
  async function call(method, suffix, body) {
   if (busy.value) return false;
   busy.value = true; error.value = '';
   try {
    const r = await fetch(base() + suffix, { method, headers: headers(), body: body ? JSON.stringify(body) : undefined, cache: 'no-store' });
    if (!r.ok) { error.value = subUserErrorText(r.status, props.lang); return false; }
    return true;
   } catch { error.value = subUserErrorText(0, props.lang); return false; }
   finally { busy.value = false; }
  }
  async function create() {
   const ok = await call('POST', '', { username: username.value.trim(), password: password.value, accessLevel: level.value });
   password.value = '';
   if (ok) { username.value = ''; await load(); }
  }
  async function setLevel(row, value) { if (await call('PUT', '/' + row.accountId, { accessLevel: value })) await load(); }
  async function setEnabled(row) { if (await call('PUT', '/' + row.accountId, { enabled: !row.enabled })) await load(); }
  async function doReset(row) {
   const ok = await call('PUT', '/' + row.accountId, { newPassword: resetPassword.value });
   resetPassword.value = '';
   if (ok) resetFor.value = '';
  }
  async function remove(row) {
   if (!window.confirm(t('Xóa người dùng phụ ' + row.username + '?', 'Remove sub-user ' + row.username + '?'))) return;
   if (await call('DELETE', '/' + row.accountId)) await load();
  }
  onMounted(load);
  watch(() => props.tenant, load);
  return { rows, error, busy, denied, username, password, level, resetFor, resetPassword, create, setLevel, setEnabled, doReset, remove, t, levelLabel, LEVELS };
 },
 template: `<section data-page="sub-users" class="account-panel"><h3>{{t('Người dùng phụ','Sub-users')}}</h3>
 <p v-if="!tenant" class="notice">{{t('Chọn khách hàng ở trang Websites trước.','Pick a customer on the Websites page first.')}}</p>
 <p v-else-if="denied" class="notice">{{t('Chỉ chủ tài khoản mới quản lý được người dùng phụ.','Only the account owner can manage sub-users.')}}</p>
 <template v-else>
  <p class="notice">{{t('Thêm thêm người đăng nhập cho khách hàng này. "Chỉ xem" không thay đổi được gì; "Quản lý" làm được mọi việc trừ quản lý người dùng phụ. Tối đa 10.','Add more logins for this customer. "View only" cannot change anything; "Manager" can do everything except manage sub-users. Up to 10.')}}</p>
  <p v-if="error" role="alert">{{error}}</p>
  <ul v-if="rows.length" class="sub-user-list" style="list-style:none;padding:0;margin:0">
   <li v-for="r in rows" :key="r.accountId" style="border:1px solid var(--line,#ccd);border-radius:6px;padding:.6rem;margin:0 0 .6rem;min-width:0;overflow-wrap:anywhere">
    <p style="margin:0 0 .4rem"><strong>{{r.username}}</strong> · {{r.enabled?t('Đang hoạt động','Active'):t('Đã tắt','Disabled')}}</p>
    <label>{{t('Quyền','Access')}}<select :value="r.accessLevel" :disabled="busy" style="max-width:100%" @change="setLevel(r,$event.target.value)"><option v-for="(v,k) in LEVELS" :key="k" :value="k">{{levelLabel(k,lang)}}</option></select></label>
    <div class="actions"><button type="button" class="language" :disabled="busy" @click="setEnabled(r)">{{r.enabled?t('Tắt','Disable'):t('Bật','Enable')}}</button>
     <button type="button" class="language" :disabled="busy" @click="resetFor=resetFor===r.accountId?'':r.accountId">{{t('Đặt lại mật khẩu','Reset password')}}</button>
     <button type="button" class="language" :disabled="busy" @click="remove(r)">{{t('Xóa','Remove')}}</button></div>
    <form v-if="resetFor===r.accountId" @submit.prevent="doReset(r)" autocomplete="off"><label>{{t('Mật khẩu mới (≥ 12 ký tự)','New password (12+ characters)')}}<input type="password" v-model="resetPassword" minlength="12" autocomplete="new-password" required></label><button type="submit" :disabled="busy">{{t('Lưu','Save')}}</button></form></li></ul>
  <p v-else-if="!error">{{t('Chưa có người dùng phụ.','No sub-users yet.')}}</p>
  <form @submit.prevent="create" autocomplete="off"><div class="fields">
   <label>{{t('Tên đăng nhập','Username')}}<input v-model="username" minlength="3" maxlength="64" pattern="[a-z0-9._\\-]+" autocomplete="off" required></label>
   <label>{{t('Mật khẩu (≥ 12 ký tự)','Password (12+ characters)')}}<input type="password" v-model="password" minlength="12" autocomplete="new-password" required></label>
   <label>{{t('Quyền','Access')}}<select v-model="level"><option v-for="(v,k) in LEVELS" :key="k" :value="k">{{levelLabel(k,lang)}}</option></select></label></div>
   <button type="submit" :disabled="busy">{{t('Thêm người dùng phụ','Add sub-user')}}</button></form>
 </template></section>`
};
