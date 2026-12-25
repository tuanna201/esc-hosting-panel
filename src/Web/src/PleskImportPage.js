import { computed, onUnmounted, ref } from 'vue';

// Pure helpers (unit tested). The API key is only ever held in the form field and sent in the request body.
export const KIND_LABELS = { reseller: ['Đại lý', 'Reseller'], customer: ['Khách hàng', 'Customer'], plan: ['Gói dịch vụ', 'Plan'], subscription: ['Thuê bao', 'Subscription'], assignment: ['Gán đại lý', 'Reseller link'], admin: ['Quản trị Plesk', 'Plesk admin'] };
export const ACTION_LABELS = { create: ['Sẽ tạo', 'Will create'], 'already-imported': ['Đã nhập trước đó', 'Already imported'], conflict: ['Xung đột', 'Conflict'], skip: ['Bỏ qua', 'Skipped'] };
export const ERROR_TEXT = {
 host_not_allowed: ['Máy chủ Plesk chưa nằm trong danh sách cho phép (ESC_PANEL_PLESK_ALLOWED_HOSTS).', 'Plesk host is not on the allow-list (ESC_PANEL_PLESK_ALLOWED_HOSTS).'],
 http_not_allowed: ['Chỉ cho phép HTTPS. Dùng cổng 8443.', 'HTTPS only. Use port 8443.'],
 invalid_host: ['Tên máy chủ không hợp lệ.', 'Invalid host name.'], invalid_port: ['Cổng không hợp lệ.', 'Invalid port.'],
 invalid_key: ['API key không hợp lệ.', 'Invalid API key.'], unauthorized: ['Plesk từ chối API key.', 'Plesk rejected the API key.'],
 connect_failed: ['Không kết nối được tới Plesk (kiểm tra địa chỉ, cổng, chứng chỉ TLS).', 'Could not reach Plesk (check address, port, TLS certificate).'],
 timeout: ['Plesk không phản hồi kịp.', 'Plesk timed out.'], bad_response: ['Plesk trả dữ liệu không đọc được.', 'Unreadable Plesk response.'],
 response_too_large: ['Dữ liệu từ Plesk quá lớn.', 'Plesk response too large.'], plesk_import_disabled: ['Tính năng đang tắt (ESC_PANEL_PLESK_IMPORT=1 để bật).', 'Feature is off (set ESC_PANEL_PLESK_IMPORT=1).']
};
export function errorText(code, lang) { const e = ERROR_TEXT[code]; return e ? e[lang === 'vi' ? 0 : 1] : null; }
export function connectionBody(form, extra = {}) {
 return { host: form.host.trim(), port: Number(form.port) || 8443, https: true, apiKey: form.apiKey, ...extra };
}
export function formError(form) {
 if (!form.host.trim()) return 'host';
 if (!/^[A-Za-z0-9.-]+$/.test(form.host.trim())) return 'host';
 const port = Number(form.port); if (!Number.isInteger(port) || port < 1 || port > 65535) return 'port';
 if (!form.apiKey || /\s/.test(form.apiKey)) return 'key';
 return '';
}
export function summaryRows(items) {
 const rows = {};
 for (const i of items || []) { const k = i.kind + '|' + i.action; rows[k] = (rows[k] || 0) + 1; }
 return Object.entries(rows).map(([k, n]) => { const [kind, action] = k.split('|'); return { kind, action, count: n }; })
  .sort((a, b) => a.kind.localeCompare(b.kind) || a.action.localeCompare(b.action));
}
export function creatable(items) { return (items || []).filter(i => i.action === 'create').length; }

export default {
 props: { token: String, lang: String, principal: Object },
 setup(props) {
  const t = (vi, en) => props.lang === 'vi' ? vi : en;
  const form = ref({ host: '', port: 8443, apiKey: '' });
  const busy = ref(false), error = ref(''), notice = ref(''), report = ref(null), runs = ref([]), confirmed = ref(false), rollbackResult = ref(null);
  const scope = new AbortController();
  onUnmounted(() => { scope.abort(); form.value.apiKey = ''; });
  const admin = computed(() => props.principal?.role === 'Admin');
  const rows = computed(() => summaryRows(report.value?.items));
  const shown = ref('create');
  const items = computed(() => (report.value?.items || []).filter(i => shown.value === 'all' || i.action === shown.value).slice(0, 500));
  async function call(path, body, method = 'POST') {
   const r = await fetch('/api/v1/admin/plesk-import' + path, { method, signal: scope.signal, cache: 'no-store',
    headers: { Authorization: 'Bearer ' + props.token, 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body) });
   const data = await r.json().catch(() => null);
   if (!r.ok) throw Object.assign(Error('HTTP ' + r.status), { status: r.status, code: data?.code });
   return data;
  }
  async function run(work) {
   if (busy.value || !admin.value) return;
   busy.value = true; error.value = ''; notice.value = '';
   try { await work(); }
   catch (e) {
    if (scope.signal.aborted) return;
    error.value = errorText(e.code, props.lang) || (e.status === 403 ? t('Không đủ quyền.', 'Not allowed.') : e.status === 401 ? t('Phiên đăng nhập đã hết hạn.', 'Session expired.') : t('Thao tác thất bại.', 'The operation failed.'));
   } finally { if (!scope.signal.aborted) busy.value = false; }
  }
  const invalid = computed(() => formError(form.value));
  const test = () => run(async () => { const r = await call('/test', connectionBody(form.value)); notice.value = t('Kết nối thành công (chỉ đọc): ', 'Connected (read only): ') + (r.platform || 'ok'); });
  const preview = () => run(async () => { report.value = await call('/preview', connectionBody(form.value)); confirmed.value = false; rollbackResult.value = null; notice.value = t('Xem trước xong. Chưa có gì được ghi vào panel.', 'Preview done. Nothing was written.'); });
  const importNow = () => run(async () => {
   if (!confirmed.value) return;
   report.value = await call('/run', connectionBody(form.value, { confirm: true }));
   confirmed.value = false; form.value.apiKey = '';
   notice.value = t('Đã nhập. Tài khoản được tạo ở trạng thái tắt; chủ tài khoản đặt lại mật khẩu để đăng nhập.', 'Imported. Accounts are created disabled; owners must reset their password to sign in.');
   runs.value = await call('/runs', undefined, 'GET');
  });
  const loadRuns = () => run(async () => { runs.value = await call('/runs', undefined, 'GET'); });
  const rollback = id => run(async () => {
   if (!window.confirm(t('Gỡ các đối tượng do lần nhập này tạo ra?', 'Remove the objects created by this run?'))) return;
   rollbackResult.value = await call('/runs/' + encodeURIComponent(id) + '/rollback', { confirm: true });
   runs.value = await call('/runs', undefined, 'GET');
  });
  const label = (map, key) => (map[key] || [key, key])[props.lang === 'vi' ? 0 : 1];
  return { t, form, busy, error, notice, report, runs, confirmed, rollbackResult, rows, items, shown, invalid, test, preview, importNow, loadRuns, rollback, label, KIND_LABELS, ACTION_LABELS, creatable };
 },
 template: `<section class="plesk-import">
  <h2>{{t('Nhập từ Plesk','Import from Plesk')}}</h2>
  <p class="notice">{{t('Chỉ đọc từ Plesk. Bước này nhập khách hàng, đại lý, gói và thuê bao (không nhập tệp, cơ sở dữ liệu, thư; chưa tạo gì trên IIS). API key chỉ dùng cho yêu cầu hiện tại, không được lưu.','Read-only from Plesk. This step imports customers, resellers, plans and subscription records only (no files, databases or mail; nothing is created on IIS). The API key is used for the current request and never stored.')}}</p>
  <form @submit.prevent="preview" autocomplete="off">
   <div class="fields">
    <label>{{t('Máy chủ Plesk','Plesk host')}}<input v-model="form.host" maxlength="128" required placeholder="plesk.example.com"></label>
    <label>{{t('Cổng (HTTPS)','Port (HTTPS)')}}<input v-model="form.port" type="number" min="1" max="65535"></label>
    <label>API key<input v-model="form.apiKey" type="password" maxlength="256" autocomplete="new-password" required></label>
   </div>
   <div class="actions">
    <button type="button" :disabled="busy||!!invalid" @click="test">{{t('Thử kết nối','Test connection')}}</button>
    <button :disabled="busy||!!invalid">{{t('Xem trước (không ghi)','Preview (no writes)')}}</button>
    <button type="button" :disabled="busy" @click="loadRuns">{{t('Các lần nhập','Import runs')}}</button>
   </div>
  </form>
  <p v-if="notice" class="notice" role="status">{{notice}}</p>
  <p v-if="error" role="alert">{{error}}</p>
  <div v-if="report" class="plesk-report">
   <h3>{{report.dryRun?t('Kết quả xem trước','Preview result'):t('Kết quả nhập','Import result')}}</h3>
   <div class="table-wrap"><table><thead><tr><th>{{t('Loại','Type')}}</th><th>{{t('Hành động','Action')}}</th><th>{{t('Số lượng','Count')}}</th></tr></thead>
    <tbody><tr v-for="r in rows" :key="r.kind+r.action"><td>{{label(KIND_LABELS,r.kind)}}</td><td>{{label(ACTION_LABELS,r.action)}}</td><td>{{r.count}}</td></tr></tbody></table></div>
   <p v-if="report.summary && report.summary['domainAlias.deferred']">{{t('Alias/addon domain chưa nhập trong bước này: ','Alias/addon domains not imported in this step: ')}}{{report.summary['domainAlias.deferred']}}</p>
   <label>{{t('Lọc','Show')}} <select v-model="shown"><option value="create">{{t('Sẽ tạo','Will create')}}</option><option value="conflict">{{t('Xung đột','Conflicts')}}</option><option value="skip">{{t('Bỏ qua','Skipped')}}</option><option value="already-imported">{{t('Đã nhập','Already imported')}}</option><option value="all">{{t('Tất cả','All')}}</option></select></label>
   <div class="table-wrap"><table><thead><tr><th>{{t('Loại','Type')}}</th><th>{{t('Tên','Name')}}</th><th>{{t('Hành động','Action')}}</th><th>{{t('Ghi chú','Note')}}</th></tr></thead>
    <tbody><tr v-for="i in items" :key="i.pleskRef"><td>{{label(KIND_LABELS,i.kind)}}</td><td>{{i.name}}</td><td>{{label(ACTION_LABELS,i.action)}}</td><td>{{i.reason||i.warning||''}}</td></tr></tbody></table></div>
   <div v-if="report.dryRun && creatable(report.items)>0" class="actions">
    <label><input type="checkbox" v-model="confirmed"> {{t('Tôi hiểu: tạo '+creatable(report.items)+' đối tượng, tài khoản ở trạng thái tắt, có thể gỡ bằng Rollback.','I understand: this creates '+creatable(report.items)+' objects; accounts start disabled and the run can be rolled back.')}}</label>
    <button type="button" :disabled="busy||!confirmed||!!invalid" @click="importNow">{{t('Nhập vào panel','Import into panel')}}</button>
   </div>
   <p v-if="!report.dryRun">{{t('Mã lần nhập: ','Run id: ')}}{{report.runId}} · {{t('Đã tạo ','Created ')}}{{report.created}} · {{t('Lỗi ','Failed ')}}{{report.failed}}</p>
  </div>
  <div v-if="runs.length" class="table-wrap"><h3>{{t('Lịch sử nhập','Import history')}}</h3>
   <table><thead><tr><th>{{t('Thời gian','Started')}}</th><th>{{t('Nguồn','Source')}}</th><th>{{t('Trạng thái','Status')}}</th><th>{{t('Tạo','Created')}}</th><th></th></tr></thead>
    <tbody><tr v-for="r in runs" :key="r.runId"><td>{{r.startedUtc}}</td><td>{{r.sourceHost}}</td><td>{{r.status}}</td><td>{{r.createdCount}}</td>
     <td><button type="button" :disabled="busy||r.status==='rolled-back'" @click="rollback(r.runId)">Rollback</button></td></tr></tbody></table></div>
  <div v-if="rollbackResult"><h3>Rollback</h3><ul><li v-for="x in rollbackResult.items" :key="x.kind+x.panelRef">{{x.kind}} · {{x.outcome==='removed'?t('đã gỡ','removed'):t('giữ lại (còn dữ liệu phụ thuộc)','kept (still in use)')}}</li></ul></div>
 </section>`
};
