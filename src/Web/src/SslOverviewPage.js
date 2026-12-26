import { computed, onMounted, onUnmounted, ref } from 'vue';

// Admin overview of every website's certificate (read-only). Pure helpers are exported for tests.
export const STATUS_ORDER = ['expired', 'critical', 'failed', 'expiring', 'pending', 'none', 'valid'];
export const STATUS_LABEL = {
 expired: ['Đã hết hạn', 'Expired'], critical: ['Sắp hết hạn (≤7 ngày)', 'Expires within 7 days'], failed: ['Phát hành lỗi', 'Issue failed'],
 expiring: ['Trong vùng gia hạn', 'In renewal window'], pending: ['Đang xử lý', 'In progress'], none: ['Chưa có chứng chỉ', 'No certificate'], valid: ['Còn hạn', 'Valid']
};
export const needsAttention = status => ['expired', 'critical', 'failed', 'expiring'].includes(status);
export function statusLabel(status, lang) { const l = STATUS_LABEL[status]; return l ? l[lang === 'vi' ? 0 : 1] : status; }
export function filterRows(items, status, text) {
 const q = String(text || '').trim().toLowerCase();
 return (items || []).filter(r => (!status || (status === 'attention' ? needsAttention(r.status) : r.status === status)) &&
  (!q || [r.hostname, r.customerName, r.tenantId, r.serverId].some(v => String(v || '').toLowerCase().includes(q))));
}
export function daysText(row, lang) {
 if (row.daysLeft === null || row.daysLeft === undefined) return '—';
 if (row.daysLeft <= 0) return lang === 'vi' ? 'đã hết hạn' : 'expired';
 return row.daysLeft + (lang === 'vi' ? ' ngày' : ' days');
}

// Vietnamese / English text for the reason a set-automatic request was refused.
export function actionError(status, lang) {
 const vi = lang === 'vi';
 if (status === 401) return vi ? 'Phiên đăng nhập đã hết hạn. Hãy đăng nhập lại.' : 'Your session expired. Sign in again.';
 if (status === 403) return vi ? 'Bạn không có quyền thay đổi SSL của website này.' : 'You are not allowed to change SSL for this website.';
 if (status === 404) return vi ? 'Không tìm thấy website (có thể đã bị xóa).' : 'Website not found (it may have been removed).';
 if (status === 409) return vi ? 'Website đang có thay đổi chờ xử lý hoặc chưa sẵn sàng. Thử lại sau ít phút.' : 'The website has a pending change or is not ready. Try again in a few minutes.';
 return vi ? 'Không thực hiện được (mã lỗi ' + status + ').' : 'The request failed (HTTP ' + status + ').';
}
export function lastErrorText(code, lang) {
 const map = {
  'acme-production-not-allowed': ['Agent chưa được phép cấp chứng chỉ thật (thiếu cấu hình production).', 'The Agent is not allowed to issue real certificates (production not configured).'],
  'acme-rate-limit-guard-weekly': ['Đã đạt giới hạn 4 chứng chỉ/tuần cho tên miền này (Let\'s Encrypt). Thử lại sau.', 'Weekly limit of 4 certificates for this hostname reached. Try later.'],
  'acme-rate-limit-guard-hourly': ['Đã có 4 lần lỗi trong 1 giờ. Chờ rồi thử lại để tránh bị Let\'s Encrypt khóa.', '4 failures in the last hour. Wait before retrying to avoid a Let\'s Encrypt block.'],
  'acme-staging-failed': ['Let\'s Encrypt không xác thực được tên miền. Kiểm tra DNS trỏ đúng máy chủ và cổng 80 mở.', 'Let\'s Encrypt could not validate the domain. Check DNS points here and port 80 is open.'],
  'invalid-acme-lease': ['Đơn không hợp lệ.', 'Invalid order.']
 };
 const m = map[code];
 return m ? m[lang === 'vi' ? 0 : 1] : code;
}

export default {
 props: ['token', 'lang'],
 setup(props) {
  const data = ref(null), busy = ref(false), error = ref(''), status = ref(''), text = ref('');
  const rowBusy = ref(''), rowMsg = ref({}), rowErr = ref({});
  const t = (vi, en) => props.lang === 'vi' ? vi : en;
  const controller = new AbortController();
  onUnmounted(() => controller.abort());
  async function load() {
   if (busy.value) return;
   busy.value = true; error.value = '';
   try {
    const r = await fetch('/api/v1/admin/ssl-overview', { headers: { Authorization: 'Bearer ' + props.token }, cache: 'no-store', signal: controller.signal });
    if (!r.ok) throw new Error('HTTP ' + r.status);
    data.value = await r.json();
   } catch (e) { if (e?.name !== 'AbortError') error.value = t('Không tải được danh sách chứng chỉ.', 'Could not load certificates.'); }
   finally { busy.value = false; }
  }
  async function setAuto(r, enabled) {
   if (rowBusy.value) return;
   rowBusy.value = r.siteId; rowErr.value = { ...rowErr.value, [r.siteId]: '' }; rowMsg.value = { ...rowMsg.value, [r.siteId]: '' };
   try {
    const res = await fetch('/api/v1/tenants/' + encodeURIComponent(r.tenantId) + '/websites/' + encodeURIComponent(r.siteId) + '/ssl', {
     method: 'PUT', headers: { Authorization: 'Bearer ' + props.token, 'Content-Type': 'application/json' }, body: JSON.stringify({ enabled }), cache: 'no-store', signal: controller.signal });
    if (!res.ok) { rowErr.value = { ...rowErr.value, [r.siteId]: actionError(res.status, props.lang) }; return; }
    rowMsg.value = { ...rowMsg.value, [r.siteId]: enabled
     ? t('Đã bật SSL tự động. Đơn cấp chứng chỉ đã vào hàng chờ; Agent sẽ xử lý trong ít phút. Bấm Làm mới để xem trạng thái.', 'Automatic SSL is on. The certificate order is queued; the Agent handles it in a few minutes. Press Refresh to see the status.')
     : t('Đã tắt SSL tự động.', 'Automatic SSL is off.') };
    busy.value = false; await load();
   } catch (e) { if (e?.name !== 'AbortError') rowErr.value = { ...rowErr.value, [r.siteId]: t('Không kết nối được máy chủ.', 'Could not reach the server.') }; }
   finally { rowBusy.value = ''; }
  }
  onMounted(load);
  const rows = computed(() => filterRows(data.value?.items, status.value, text.value));
  const acmeProduction = computed(() => data.value?.acmeDirectory === 'production');
  const counts = computed(() => data.value?.counts || {});
  const attention = computed(() => (data.value?.items || []).filter(r => needsAttention(r.status)).length);
  const date = v => v ? new Date(v).toLocaleDateString(props.lang === 'vi' ? 'vi-VN' : 'en-US') : '—';
  return { acmeProduction, data, busy, error, status, text, rows, counts, attention, load, t, date, statusLabel, daysText, STATUS_ORDER, rowBusy, rowMsg, rowErr, setAuto, lastErrorText };
 },
 template: `<section data-page="ssl-overview"><h2>{{t('Chứng chỉ SSL','SSL certificates')}}</h2>
 <p class="notice">{{t('Hiển thị chứng chỉ phát hành qua ACME của từng website, ngày hết hạn và trạng thái tự gia hạn; bật hoặc tắt SSL tự động ngay trên từng dòng. Chứng chỉ do khách tự tải lên chưa được hỗ trợ. Việc gia hạn chạy bằng bộ lập lịch riêng (ESC_PANEL_SSL_RENEWAL_SCHEDULER=1); việc phát hành do Agent thực hiện sau khi đơn vào hàng chờ.','Shows each website\\'s ACME certificate, expiry and auto-renew state; enable or disable automatic SSL right on each row. Customer-uploaded certificates are not supported. Renewal runs from a separate scheduler (ESC_PANEL_SSL_RENEWAL_SCHEDULER=1); the Agent issues the certificate after the order is queued.')}}</p>
 <p v-if="data" data-role="acme-directory" :class="acmeProduction?'':'warn'"><strong>{{acmeProduction?t('Let\\'s Encrypt: PRODUCTION','Let\\'s Encrypt: PRODUCTION'):t('Let\\'s Encrypt: STAGING (chứng chỉ thử, trình duyệt không tin cậy)','Let\\'s Encrypt: STAGING (test certificates, browsers do not trust them)')}}</strong> · {{t('Đổi bằng ESC_PANEL_ACME_DIRECTORY trên panel; production còn cần ESC_AGENT_ACME_PRODUCTION=1 trên Agent và khóa tài khoản riêng. Panel từ chối đơn khi sắp chạm giới hạn của Let\\'s Encrypt (4 chứng chỉ/tuần/tên miền, 4 lần lỗi/giờ).','Switch with ESC_PANEL_ACME_DIRECTORY on the panel; production also needs ESC_AGENT_ACME_PRODUCTION=1 on the Agent and a separate account key. The panel refuses orders close to the Let\\'s Encrypt limits (4 certificates/week/hostname, 4 failures/hour).')}}</p>
 <p v-if="data" data-role="ssl-summary" :class="attention?'warn':''"><strong>{{attention}}</strong> {{t('website cần chú ý','websites need attention')}} · <span v-for="s in STATUS_ORDER" :key="s" v-show="counts[s]">{{statusLabel(s,lang)}}: {{counts[s]}} · </span></p>
 <form class="customer-list-toolbar" @submit.prevent="load">
  <label>{{t('Trạng thái','Status')}}<select v-model="status" data-field="status"><option value="">{{t('Tất cả','All')}}</option><option value="attention">{{t('Cần chú ý','Needs attention')}}</option><option v-for="s in STATUS_ORDER" :key="s" :value="s">{{statusLabel(s,lang)}}</option></select></label>
  <label>{{t('Tìm tên miền hoặc khách hàng','Search domain or customer')}}<input v-model="text" type="search" maxlength="253"></label>
  <button type="submit" :disabled="busy">{{t('Làm mới','Refresh')}}</button>
 </form>
 <p v-if="error" role="alert">{{error}}</p>
 <div v-if="rows.length" class="table-wrap"><table><thead><tr><th>{{t('Tên miền','Domain')}}</th><th>{{t('Khách hàng','Customer')}}</th><th>{{t('Máy chủ','Server')}}</th><th>{{t('Trạng thái','Status')}}</th><th>{{t('Hết hạn','Expires')}}</th><th>{{t('Còn lại','Left')}}</th><th>{{t('Tự gia hạn','Auto-renew')}}</th><th>HTTPS</th><th>{{t('Thao tác','Actions')}}</th></tr></thead><tbody>
  <tr v-for="r in rows" :key="r.siteId" :data-status="r.status"><td><strong>{{r.hostname}}</strong></td><td>{{r.customerName}}<br><small>{{r.tenantId}}</small></td><td>{{r.serverId}}</td>
  <td>{{statusLabel(r.status,lang)}}<br v-if="r.lastError&&r.status!=='valid'"><small v-if="r.lastError&&r.status!=='valid'">{{lastErrorText(r.lastError,lang)}}</small></td><td>{{date(r.notAfterUtc)}}</td><td>{{daysText(r,lang)}}</td>
  <td>{{r.autoRenew?t('Bật','On')+' ('+r.renewBeforeDays+' '+t('ngày trước hạn','days before')+')':t('Tắt','Off')}}</td><td>{{r.httpsRedirect?t('Chuyển hướng bật','Redirect on'):'—'}}</td>
  <td><div class="actions"><button v-if="!r.autoRenew" type="button" data-action="ssl-enable" :disabled="!!rowBusy" @click="setAuto(r,true)">{{t('Bật SSL tự động','Enable automatic SSL')}}</button><button v-else type="button" data-action="ssl-disable" :disabled="!!rowBusy" @click="setAuto(r,false)">{{t('Tắt tự động','Disable automatic')}}</button></div>
  <small v-if="rowMsg[r.siteId]" data-role="row-msg">{{rowMsg[r.siteId]}}</small><small v-if="rowErr[r.siteId]" role="alert" data-role="row-err">{{rowErr[r.siteId]}}</small></td></tr></tbody></table></div>
 <p v-else-if="data&&!busy&&!(data.items||[]).length" data-role="ssl-empty" class="notice">{{t('Chưa có website nào để cấp chứng chỉ. Hãy tạo website và gắn tên miền; sau đó vào Website → SSL tự động của từng website để bật cấp chứng chỉ. Khi chưa có đơn nào, danh sách này sẽ trống.','There are no websites to certify yet. Create a website and attach a domain, then open Websites → Automatic SSL for that site to request a certificate. This list stays empty until a site exists.')}}</p>
 <p v-else-if="data&&!busy">{{t('Không có website phù hợp.','No matching websites.')}}</p></section>`
};
