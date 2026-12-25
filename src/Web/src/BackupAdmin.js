import { computed, onMounted, onUnmounted, ref } from 'vue';
import { coveragePercent, formatBytes, originLabel, scheduleBody, scheduleError } from './backupHelpers.js';
import { stateLabel } from './feedback.js';

// Admin-only view over every customer's backups plus the default schedule. Read-only except for the schedule,
// which the API accepts only when ESC_PANEL_BACKUP_MANAGE=1.
export default {
 props: { token: String, lang: String },
 setup(props) {
  const t = (vi, en) => props.lang === 'vi' ? vi : en;
  const scope = new AbortController();
  onUnmounted(() => scope.abort());
  const busy = ref(false), error = ref(''), notice = ref('');
  const overview = ref(null), stateFilter = ref(''), tenantFilter = ref('');
  const manage = ref(false), inherited = ref(0), confirmed = ref(false);
  const form = ref({ scope: 'full', cadence: 'daily', dayOfWeek: 1, timeUtc: '02:00', retentionDays: 7, enabled: false });
  async function call(path, method = 'GET', body) {
   const r = await fetch('/api/v1/admin' + path, { method, signal: scope.signal, cache: 'no-store',
    headers: { Authorization: 'Bearer ' + props.token, ...(body === undefined ? {} : { 'Content-Type': 'application/json' }) }, body: body === undefined ? undefined : JSON.stringify(body) });
   if (!r.ok) throw Object.assign(Error('HTTP ' + r.status), { status: r.status });
   return r.status === 204 ? null : r.json();
  }
  async function run(work) {
   if (busy.value) return; busy.value = true; error.value = ''; notice.value = '';
   try { await work(); }
   catch (e) { if (scope.signal.aborted) return; error.value = e.status === 403 ? t('Không đủ quyền.', 'Not allowed.') : e.status === 409 ? t('Không thể áp dụng (xung đột).', 'Cannot apply (conflict).') : e.status === 404 ? t('Tính năng đang tắt (ESC_PANEL_BACKUP_MANAGE=1 để bật).', 'Feature is off (set ESC_PANEL_BACKUP_MANAGE=1 to enable).') : t('Thao tác thất bại.', 'The operation failed.'); }
   finally { if (!scope.signal.aborted) busy.value = false; }
  }
  async function loadOverview() {
   const q = new URLSearchParams({ limit: '50' }); if (stateFilter.value) q.set('state', stateFilter.value); if (tenantFilter.value.trim()) q.set('tenantId', tenantFilter.value.trim());
   const d = await call('/backups/overview?' + q.toString());
   overview.value = d && Array.isArray(d.byState) && Array.isArray(d.byServer) && Array.isArray(d.recent) ? d : null;
  }
  async function loadSchedule() {
   const d = await call('/backup-schedule'); if (!d || !d.schedule) return; manage.value = d.manage === true; inherited.value = d.schedule.inheritedWebsites || 0;
   form.value = { scope: d.schedule.scope, cadence: d.schedule.cadence, dayOfWeek: d.schedule.dayOfWeek ?? 1, timeUtc: d.schedule.timeUtc, retentionDays: d.schedule.retentionDays, enabled: d.schedule.enabled };
  }
  const refresh = () => run(async () => { await Promise.all([loadOverview(), loadSchedule()]); });
  onMounted(refresh);
  const invalid = computed(() => scheduleError(form.value));
  const save = () => run(async () => {
   if (!manage.value || invalid.value || !confirmed.value) return;
   await call('/backup-schedule', 'PUT', scheduleBody(form.value));
   confirmed.value = false; await loadSchedule();
   notice.value = form.value.enabled ? t('Đã lưu và áp dụng cho website chưa có lịch riêng.', 'Saved and applied to websites without their own schedule.') : t('Đã tắt lịch mặc định; lịch riêng của khách hàng không bị đổi.', 'Default schedule off; customers\' own schedules are unchanged.');
  });
  const coverage = computed(() => coveragePercent(overview.value));
  const rows = computed(() => (overview.value?.recent || []).slice(0, 50));
  const when = v => new Date(v).toLocaleString(props.lang === 'vi' ? 'vi-VN' : 'en-US');
  return { t, busy, error, notice, overview, stateFilter, tenantFilter, manage, inherited, confirmed, form, invalid, save, refresh, loadOverview, run, coverage, rows, when, formatBytes, originLabel, stateLabel };
 },
 template: `<section class="backup-admin" data-role="backup-admin">
  <h3>{{t('Tổng quan sao lưu (toàn hệ thống)','Backup overview (all customers)')}}</h3>
  <p class="notice">{{t('Chỉ đọc. Số liệu lấy từ bản ghi trong panel, chưa chứng minh phục hồi được; hãy thử phục hồi định kỳ trên môi trường thử.','Read only. Figures come from panel records and do not prove a restore works; test restores on a lab site regularly.')}}</p>
  <div v-if="overview" class="summary-tiles">
   <article class="summary-tile"><h4>{{t('Website có backup 7 ngày','Websites with a 7-day backup')}}</h4><strong>{{overview.websitesWithRecentReady}} / {{overview.websites}}<span v-if="coverage!==null"> ({{coverage}}%)</span></strong></article>
   <article class="summary-tile"><h4>{{t('Website có lịch bật','Websites with a schedule')}}</h4><strong>{{overview.websitesWithSchedule}}</strong></article>
   <article class="summary-tile"><h4>{{t('Backup lỗi 24 giờ qua','Failed in last 24 h')}}</h4><strong>{{overview.failedLast24Hours}}</strong></article>
  </div>
  <div v-if="overview" class="table-wrap"><table><thead><tr><th>{{t('Trạng thái','State')}}</th><th>{{t('Số bản','Sets')}}</th><th>{{t('Dung lượng','Size')}}</th></tr></thead>
   <tbody><tr v-for="s in overview.byState" :key="s.state"><td>{{stateLabel(s.state,lang)}}</td><td>{{s.count}}</td><td>{{formatBytes(s.sizeBytes)}}</td></tr></tbody></table></div>
  <div v-if="overview && overview.byServer.length" class="table-wrap"><table><thead><tr><th>{{t('Máy chủ','Server')}}</th><th>{{t('Bản sao lưu','Backups')}}</th><th>{{t('Dung lượng','Size')}}</th></tr></thead>
   <tbody><tr v-for="s in overview.byServer" :key="s.serverId"><td>{{s.serverId}}</td><td>{{s.count}}</td><td>{{formatBytes(s.sizeBytes)}}</td></tr></tbody></table></div>
  <div class="fields">
   <label>{{t('Trạng thái','State')}}<select v-model="stateFilter" @change="run(loadOverview)"><option value="">{{t('Tất cả','All')}}</option><option value="ready">ready</option><option value="needsAttention">needsAttention</option><option value="queued">queued</option><option value="running">running</option><option value="deleting">deleting</option></select></label>
   <label>{{t('Mã khách hàng','Tenant id')}}<input v-model="tenantFilter" maxlength="128" @keyup.enter="run(loadOverview)"></label>
  </div>
  <div class="actions"><button type="button" :disabled="busy" @click="refresh">{{t('Làm mới','Refresh')}}</button></div>
  <div v-if="rows.length" class="table-wrap"><table><thead><tr><th>{{t('Thời gian','Created')}}</th><th>{{t('Khách hàng','Tenant')}}</th><th>Website</th><th>{{t('Máy chủ','Server')}}</th><th>{{t('Phạm vi','Scope')}}</th><th>{{t('Nguồn','Origin')}}</th><th>{{t('Trạng thái','State')}}</th><th>{{t('Lưu đến','Retain until')}}</th><th>{{t('Dung lượng','Size')}}</th></tr></thead>
   <tbody><tr v-for="r in rows" :key="r.backupId"><td>{{when(r.createdUtc)}}</td><td>{{r.tenantId}}</td><td>{{r.hostname}}</td><td>{{r.serverId}}</td><td>{{r.scope}}</td><td>{{originLabel(r.origin,lang)}}</td><td>{{stateLabel(r.state,lang)}}</td><td>{{when(r.retentionUntilUtc)}}</td><td>{{formatBytes(r.totalSizeBytes)}}</td></tr></tbody></table></div>
  <h3>{{t('Lịch sao lưu mặc định','Default backup schedule')}}</h3>
  <p class="notice">{{t('Áp dụng cho website chưa có lịch riêng (giờ UTC, mỗi website lệch ngẫu nhiên tối đa 60 phút để không chạy cùng lúc). Khách hàng tự đặt lịch riêng thì không bị thay đổi; thời hạn lưu không vượt quá gói của họ.','Applies to websites without their own schedule (UTC; each website is offset by up to 60 minutes so they do not all run at once). A schedule set by the customer is never changed; retention never exceeds their plan.')}} {{t('Đang áp dụng cho','Currently applied to')}} {{inherited}} website.</p>
  <p v-if="!manage" class="notice" data-role="manage-off">{{t('Đang tắt: đặt ESC_PANEL_BACKUP_MANAGE=1 trên API để chỉnh lịch mặc định.','Off: set ESC_PANEL_BACKUP_MANAGE=1 on the API to edit the default schedule.')}}</p>
  <form @submit.prevent="save">
   <div class="fields">
    <label>{{t('Phạm vi','Scope')}}<select v-model="form.scope"><option value="full">Full</option><option value="files">Files</option><option value="databases">Databases</option></select></label>
    <label>{{t('Chu kỳ','Cadence')}}<select v-model="form.cadence"><option value="daily">{{t('Hàng ngày','Daily')}}</option><option value="weekly">{{t('Hàng tuần','Weekly')}}</option></select></label>
    <label v-if="form.cadence==='weekly'">{{t('Ngày trong tuần','Day of week')}}<select v-model.number="form.dayOfWeek"><option :value="0">Sun</option><option :value="1">Mon</option><option :value="2">Tue</option><option :value="3">Wed</option><option :value="4">Thu</option><option :value="5">Fri</option><option :value="6">Sat</option></select></label>
    <label>{{t('Giờ UTC','UTC time')}}<input type="time" v-model="form.timeUtc" required></label>
    <label>{{t('Lưu giữ (ngày)','Retention (days)')}}<input type="number" min="1" max="90" v-model.number="form.retentionDays" required></label>
   </div>
   <label><input type="checkbox" v-model="form.enabled" :disabled="!manage"> {{t('Bật lịch mặc định','Enable default schedule')}}</label>
   <label class="notice"><input type="checkbox" v-model="confirmed" :disabled="!manage"> {{t('Tôi xác nhận áp dụng cho mọi website chưa có lịch riêng (tắt sẽ gỡ các lịch kế thừa).','I confirm applying this to every website without its own schedule (turning it off removes inherited schedules).')}}</label>
   <button :disabled="busy||!manage||!!invalid||!confirmed">{{t('Lưu lịch mặc định','Save default schedule')}}</button>
  </form>
  <p v-if="notice" class="notice" role="status">{{notice}}</p>
  <p v-if="error" role="alert">{{error}}</p>
 </section>`
};
