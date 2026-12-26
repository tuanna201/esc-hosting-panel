import { onMounted, onUnmounted, ref, watch } from 'vue';

// "Thư mục có mật khẩu": per-website folders that ask visitors for a user name and password (HTTP Basic, enforced by the ESC IIS module).
// The server turns this on with ESC_PANEL_PROTECTED_DIRS=1; while it is off the list endpoint answers 501 and this page says so.
// Passwords live only in local refs, are sent once in the request body and are cleared right after.
const ERRORS = {
 400: ['Kiểm tra lại: thư mục là đường dẫn tương đối (không .., không .well-known), tên đăng nhập 3-32 ký tự, mật khẩu 10-128 ký tự ASCII.', 'Check the input: a relative folder (no .., no .well-known), user name 3-32 characters, password 10-128 ASCII characters.'],
 403: ['Bạn không có quyền với website này.', 'You have no access to this website.'],
 409: ['Không thực hiện được: website cần HTTPS hợp lệ, hoặc đã đủ giới hạn / trùng tên, hoặc đang có tác vụ khác chạy. Thử lại sau ít phút.', 'Not possible: the website needs valid HTTPS, a limit is reached, the name exists, or another task is running. Try again shortly.'],
 501: ['Tính năng thư mục có mật khẩu chưa được bật trên máy chủ này.', 'Password-protected directories are not enabled on this server.']
};
export const protectedDirsError = (status, lang) => (ERRORS[status] || ['Không thực hiện được yêu cầu.', 'Could not complete the request.'])[lang === 'vi' ? 0 : 1];
export const SYNC = { none: ['Chưa áp dụng', 'Not applied'], queued: ['Đang chờ Agent', 'Waiting for the Agent'], leased: ['Agent đang áp dụng', 'Agent is applying'], succeeded: ['Đã áp dụng', 'Applied'], needsAttention: ['Cần kiểm tra', 'Needs attention'], failed: ['Lỗi', 'Failed'] };
export const syncLabel = (state, lang) => (SYNC[state] || [state, state])[lang === 'vi' ? 0 : 1];

// 20 random characters from an unambiguous alphabet (browser crypto, rejection-free because 64 divides 256).
export function generatePassword(random = globalThis.crypto) {
 const alphabet = 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789-_@#%+=';
 const bytes = random.getRandomValues(new Uint8Array(20));
 return Array.from(bytes, b => alphabet[b % 64]).join('');
}
export const validPassword = value => typeof value === 'string' && value.length >= 10 && value.length <= 128 && /^[\x20-\x7e]+$/.test(value);
export const validLogin = value => /^[A-Za-z0-9][A-Za-z0-9._-]{2,31}$/.test(value);

export default {
 props: ['token', 'tenant', 'siteId', 'lang'],
 setup(props) {
  const t = (vi, en) => props.lang === 'vi' ? vi : en;
  const dirs = ref([]), syncState = ref('none'), enabled = ref(null), busy = ref(false), error = ref('');
  const path = ref(''), realm = ref(''), userDir = ref(''), login = ref(''), password = ref(''), shown = ref(false);
  const controller = new AbortController();
  onUnmounted(() => { controller.abort(); password.value = ''; });
  const base = () => '/api/v1/tenants/' + encodeURIComponent(props.tenant) + '/websites/' + encodeURIComponent(props.siteId) + '/protected-dirs';
  const headers = () => ({ Authorization: 'Bearer ' + props.token, 'Content-Type': 'application/json' });
  async function load() {
   dirs.value = []; if (!props.tenant || !props.siteId) return;
   try {
    const r = await fetch(base(), { headers: headers(), cache: 'no-store', signal: controller.signal });
    if (r.status === 501) { enabled.value = false; return; }
    if (!r.ok) { error.value = protectedDirsError(r.status, props.lang); return; }
    const data = await r.json(); enabled.value = true; dirs.value = data.dirs; syncState.value = data.syncState; error.value = '';
   } catch (e) { if (e?.name !== 'AbortError') error.value = protectedDirsError(0, props.lang); }
  }
  async function call(method, suffix, body) {
   if (busy.value) return false;
   busy.value = true; error.value = '';
   try {
    const r = await fetch(base() + suffix, { method, headers: headers(), cache: 'no-store', body: body ? JSON.stringify(body) : undefined });
    if (!r.ok) { error.value = protectedDirsError(r.status, props.lang); return false; }
    return true;
   } catch { error.value = protectedDirsError(0, props.lang); return false; }
   finally { busy.value = false; }
  }
  async function addDir() {
   if (!path.value.trim()) return;
   if (await call('POST', '', { path: path.value.trim(), realm: realm.value.trim() || null })) { path.value = ''; realm.value = ''; await load(); }
  }
  async function removeDir(dir) {
   if (!window.confirm(t('Gỡ bảo vệ thư mục "' + dir.path + '"? Thư mục sẽ mở công khai trở lại.', 'Remove protection from "' + dir.path + '"? The folder becomes public again.'))) return;
   if (await call('DELETE', '/' + dir.dirId)) await load();
  }
  async function saveUser() {
   if (!userDir.value || !validLogin(login.value) || !validPassword(password.value)) { error.value = protectedDirsError(400, props.lang); return; }
   const ok = await call('POST', '/' + userDir.value + '/users', { loginName: login.value, password: password.value });
   password.value = ''; shown.value = false;
   if (ok) { login.value = ''; await load(); }
  }
  async function removeUser(dir, user) {
   if (!window.confirm(t('Xóa người dùng "' + user.loginName + '"?', 'Remove user "' + user.loginName + '"?'))) return;
   if (await call('DELETE', '/' + dir.dirId + '/users/' + user.userId)) await load();
  }
  function fill() { password.value = generatePassword(); shown.value = true; }
  onMounted(load);
  watch(() => [props.tenant, props.siteId], load);
  return { t, dirs, syncState, enabled, busy, error, path, realm, userDir, login, password, shown, load, addDir, removeDir, saveUser, removeUser, fill, syncLabel };
 },
 template: `<div class="protected-dirs">
  <p v-if="enabled===false" class="notice">{{t('Tính năng thư mục có mật khẩu chưa được bật trên máy chủ này.','Password-protected directories are not enabled on this server.')}}</p>
  <template v-else-if="enabled">
   <p class="notice">{{t('Khách truy cập phải nhập tên và mật khẩu (qua HTTPS) để mở thư mục. Mật khẩu chỉ được lưu dưới dạng băm, không xem lại được. Thư mục không có người dùng nào sẽ không ai truy cập được.','Visitors must enter a user name and password (over HTTPS) to open the folder. Passwords are stored only as hashes and cannot be viewed again. A folder without users is closed to everyone.')}}</p>
   <p role="status">{{t('Trạng thái áp dụng trên máy chủ','State on the server')}}: <strong>{{syncLabel(syncState,lang)}}</strong></p>
   <form @submit.prevent="addDir"><div class="fields">
    <label>{{t('Thư mục (tương đối trong thư mục gốc website)','Folder (relative to the website root)')}}<input v-model="path" maxlength="200" placeholder="private" required></label>
    <label>{{t('Tiêu đề hộp đăng nhập','Sign-in prompt text')}}<input v-model="realm" maxlength="64" placeholder="Restricted area"></label></div>
    <button :disabled="busy||!siteId">{{t('Bảo vệ thư mục','Protect folder')}}</button></form>
   <p v-if="error" role="alert">{{error}}</p>
   <div v-for="dir in dirs" :key="dir.dirId" class="table-wrap"><h4>/{{dir.path}} <small>({{dir.realm}})</small></h4>
    <ul><li v-for="u in dir.users" :key="u.userId">{{u.loginName}} <button type="button" :disabled="busy" @click="removeUser(dir,u)">{{t('Xóa','Remove')}}</button></li>
     <li v-if="!dir.users.length">{{t('Chưa có người dùng: không ai vào được thư mục này.','No users yet: nobody can open this folder.')}}</li></ul>
    <button type="button" :disabled="busy" @click="removeDir(dir)">{{t('Gỡ bảo vệ','Remove protection')}}</button></div>
   <p v-if="!dirs.length">{{t('Chưa có thư mục nào được bảo vệ.','No protected folders yet.')}}</p>
   <form v-if="dirs.length" @submit.prevent="saveUser"><h4>{{t('Thêm người dùng hoặc đổi mật khẩu','Add a user or change a password')}}</h4><div class="fields">
    <label>{{t('Thư mục','Folder')}}<select v-model="userDir" required><option value="">—</option><option v-for="d in dirs" :key="d.dirId" :value="d.dirId">/{{d.path}}</option></select></label>
    <label>{{t('Tên đăng nhập','User name')}}<input v-model="login" maxlength="32" autocomplete="off" required></label>
    <label>{{t('Mật khẩu (10-128 ký tự)','Password (10-128 characters)')}}<input v-model="password" :type="shown?'text':'password'" maxlength="128" autocomplete="new-password" required></label></div>
    <div class="actions"><button type="button" @click="fill">{{t('Tạo mật khẩu ngẫu nhiên','Generate password')}}</button>
     <button type="button" @click="shown=!shown">{{shown?t('Ẩn','Hide'):t('Hiện','Show')}}</button>
     <button :disabled="busy">{{t('Lưu người dùng','Save user')}}</button></div></form>
  </template></div>`
};
