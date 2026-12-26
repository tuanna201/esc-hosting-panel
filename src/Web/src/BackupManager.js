import { computed, onMounted, onUnmounted, ref, watch } from 'vue';
import { backupNowBody, backupNowError, filterRows, formatBytes, hasActiveWork, keepCountError, originLabel, outcomeLabel, restoreBody, restoreOptions, rowStatus, scheduleError, siteScheduleBody, statusLabel, typedConfirmOk } from './backupHelpers.js';
import { explain } from './feedback.js';

// Plesk-style Backup Manager for one tenant: one list of every backup, "Back Up Now", restore (choose components),
// download, delete, and a schedule per website. Everything here calls the API that already exists; the API repeats
// every check (tenant, retention, busy, confirmation, switch), so hiding a button here is only a convenience.
export default {
 props: { token: String, lang: String, tenant: String, websites: { type: Array, default: () => [] }, subscriptions: { type: Array, default: () => [] } },
 emits: ['need-websites'],
 setup(props, { emit }) {
  const t = (vi, en) => props.lang === 'vi' ? vi : en;
  const scope = new AbortController();
  let timer = null;
  onUnmounted(() => { scope.abort(); if (timer) clearTimeout(timer); });
  const tab = ref('list'), busy = ref(false), error = ref(''), notice = ref('');
  const manage = ref(false), rows = ref([]), loaded = ref(false);
  const filters = ref({ siteId: '', origin: '', status: '' });
  const dialog = ref(''), target = ref(null), typed = ref(''), ticked = ref(false), restoreChoice = ref('all');
  const items = ref([]), itemsFor = ref('');
  const nowForm = ref({ target: 'website', siteId: '', subscriptionId: '', scope: 'full', retentionDays: 7 });
  const subResult = ref([]);
  const schedSite = ref(''), sched = ref({ scope: 'full', cadence: 'daily', dayOfWeek: 1, timeUtc: '02:00', retentionDays: 7, keepCount: '', enabled: false }), schedNext = ref(null), schedInherited = ref(false);
  const base = () => '/api/v1/tenants/' + encodeURIComponent(props.tenant);
  const headers = json => ({ Authorization: 'Bearer ' + props.token, ...(json ? { 'Content-Type': 'application/json' } : {}) });
  async function call(path, method = 'GET', body) {
   const r = await fetch(path, { method, signal: scope.signal, cache: 'no-store', headers: headers(body !== undefined), body: body === undefined ? undefined : JSON.stringify(body) });
   if (!r.ok) { const d = await r.json().catch(() => null); throw Object.assign(Error(d?.code || 'HTTP ' + r.status), { status: r.status, code: d?.code }); }
   return r.status === 204 ? null : r.json().catch(() => null);
  }
  const fail = e => { if (!scope.signal.aborted) error.value = explain(e, props.lang); };
  async function run(work) {
   if (busy.value) return false; busy.value = true; error.value = '';
   try { await work(); return true; } catch (e) { fail(e); return false; } finally { if (!scope.signal.aborted) busy.value = false; }
  }
  async function loadRows() {
   if (!props.tenant) { rows.value = []; return; }
   const list = await call(base() + '/backups?limit=200');
   rows.value = Array.isArray(list) ? list : []; loaded.value = true; scheduleRefresh();
  }
  function scheduleRefresh() { if (timer) clearTimeout(timer); if (!scope.signal.aborted && hasActiveWork(rows.value)) timer = setTimeout(() => { if (!busy.value) loadRows().catch(() => {}); scheduleRefresh(); }, 10000); }
  async function loadFeatures() { try { const d = await call('/api/v1/backup/features'); manage.value = d?.manage === true; } catch { manage.value = false; } }
  const reload = () => run(loadRows);
  onMounted(async () => { emit('need-websites'); await loadFeatures(); await run(loadRows); });
  watch(() => props.tenant, () => { rows.value = []; loaded.value = false; closeDialog(); schedSite.value = ''; emit('need-websites'); run(loadRows); });

  const now = ref(Date.now());
  const shown = computed(() => filterRows(rows.value, filters.value, now.value));
  const siteName = id => props.websites.find(w => w.siteId === id)?.hostname || '';
  const when = v => v ? new Date(v).toLocaleString(props.lang === 'vi' ? 'vi-VN' : 'en-US') : '—';
  const statusOf = r => rowStatus(r, now.value);
  const canRestore = r => ['ready'].includes(statusOf(r));
  const canDelete = r => manage.value && statusOf(r) === 'ready';
  const canDownload = r => statusOf(r) === 'ready' || statusOf(r) === 'busy';

  function openDialog(kind, row) { dialog.value = kind; target.value = row || null; typed.value = ''; ticked.value = false; restoreChoice.value = 'all'; error.value = ''; notice.value = ''; subResult.value = []; now.value = Date.now(); }
  function closeDialog() { dialog.value = ''; target.value = null; typed.value = ''; ticked.value = false; }
  const confirmOk = computed(() => typedConfirmOk(typed.value, target.value?.hostname, ticked.value));
  const options = computed(() => restoreOptions(target.value, manage.value));

  async function submitBackupNow() {
   const f = nowForm.value; if (backupNowError(f)) return;
   const ok = await run(async () => {
    if (f.target === 'subscription') subResult.value = await call(base() + '/subscriptions/' + encodeURIComponent(f.subscriptionId) + '/backups', 'POST', backupNowBody(f)) || [];
    else await call(base() + '/websites/' + encodeURIComponent(f.siteId) + '/backups', 'POST', backupNowBody(f));
    await loadRows();
   });
   if (ok) { notice.value = t('Đã xếp hàng sao lưu. Bản sao lưu xuất hiện trong danh sách và chuyển sang "Hoàn tất" khi Agent xử lý xong.', 'Backup queued. It appears in the list and turns "Ready" when the Agent finishes.'); if (f.target !== 'subscription') closeDialog(); }
  }
  async function submitRestore() {
   const r = target.value; if (!r || !confirmOk.value || !canRestore(r)) return;
   const ok = await run(async () => { await call(base() + '/websites/' + encodeURIComponent(r.siteId) + '/backups/' + encodeURIComponent(r.backupId) + '/restore', 'POST', restoreBody(restoreChoice.value, manage.value)); await loadRows(); });
   if (ok) { closeDialog(); notice.value = manage.value ? t('Đã xếp hàng khôi phục. Hệ thống tạo bản sao lưu an toàn trước, rồi mới khôi phục.', 'Restore queued. A safety copy is taken first, then the restore runs.') : t('Đã xếp hàng khôi phục.', 'Restore queued.'); }
  }
  async function submitDelete() {
   const r = target.value; if (!r || !confirmOk.value || !canDelete(r)) return;
   const ok = await run(async () => { await call(base() + '/websites/' + encodeURIComponent(r.siteId) + '/backups/' + encodeURIComponent(r.backupId) + '/delete', 'POST', { confirm: true }); await loadRows(); });
   if (ok) { closeDialog(); notice.value = t('Bản sao lưu đã hết hạn ngay; tệp sẽ được xóa khỏi kho lưu trữ.', 'The backup expired now; its files will be removed from storage.'); }
  }
  async function showItems(r) {
   if (itemsFor.value === r.backupId) { itemsFor.value = ''; items.value = []; return; }
   await run(async () => { items.value = await call(base() + '/websites/' + encodeURIComponent(r.siteId) + '/backups/' + encodeURIComponent(r.backupId) + '/items') || []; itemsFor.value = r.backupId; });
  }
  // Download = the portable export the Agent builds. A ready export is downloaded; otherwise one is requested.
  async function download(r) {
   await run(async () => {
    const exportsUrl = base() + '/websites/' + encodeURIComponent(r.siteId) + '/backups/' + encodeURIComponent(r.backupId) + '/exports';
    const list = await call(exportsUrl) || [];
    const ready = list.find(e => e.state === 'ready' && Date.parse(e.expiresUtc) > Date.now());
    if (!ready) {
     if (!list.some(e => e.state === 'queued' || e.state === 'running')) await call(exportsUrl, 'POST');
     notice.value = t('Đang chuẩn bị tệp tải về (có thể mất vài phút). Bấm "Tải về" lại khi xong.', 'Preparing the download file (may take a few minutes). Press "Download" again when it is done.');
     return;
    }
    const d = await call(exportsUrl + '/' + encodeURIComponent(ready.exportId) + '/download-ticket', 'POST');
    if (!d?.ticket) throw Error('Missing download ticket');
    const a = document.createElement('a'); a.href = exportsUrl + '/' + encodeURIComponent(ready.exportId) + '/download?ticket=' + encodeURIComponent(d.ticket); a.download = 'esc-backup-' + r.backupId + '.escbackup.zip'; document.body.appendChild(a); a.click(); a.remove();
   });
  }

  async function loadSchedule() {
   if (!schedSite.value) return;
   await run(async () => {
    const d = await call(base() + '/websites/' + encodeURIComponent(schedSite.value) + '/backup-schedule');
    if (!d) return;
    sched.value = { scope: d.scope || 'full', cadence: d.cadence || 'daily', dayOfWeek: d.dayOfWeek ?? 1, timeUtc: d.timeUtc || '02:00', retentionDays: d.retentionDays || 7, keepCount: d.keepCount ?? '', enabled: !!d.enabled };
    schedNext.value = d.nextRunUtc || null; schedInherited.value = !!d.inherited;
   });
  }
  watch(schedSite, loadSchedule);
  const schedInvalid = computed(() => scheduleError(sched.value) || keepCountError(sched.value.keepCount));
  async function saveSchedule() {
   if (!schedSite.value || schedInvalid.value) return;
   const ok = await run(async () => { await call(base() + '/websites/' + encodeURIComponent(schedSite.value) + '/backup-schedule', 'PUT', siteScheduleBody(sched.value, manage.value)); });
   if (ok) { notice.value = t('Đã lưu lịch sao lưu.', 'Backup schedule saved.'); await loadSchedule(); }
  }
  const activeSubs = computed(() => props.subscriptions.filter(s => s.status === 'active'));
  return { t, tab, busy, error, notice, manage, rows, shown, loaded, filters, dialog, target, typed, ticked, restoreChoice, options, confirmOk, items, itemsFor, nowForm, subResult, schedSite, sched, schedNext, schedInherited, schedInvalid, activeSubs,
   reload, openDialog, closeDialog, submitBackupNow, submitRestore, submitDelete, showItems, download, loadSchedule, saveSchedule, when, statusOf, canRestore, canDelete, canDownload, siteName, formatBytes, originLabel, statusLabel, outcomeLabel, backupNowError };
 },
 template: `<section class="backup-manager" data-role="backup-manager">
  <div class="tabs" role="tablist"><button type="button" role="tab" :aria-selected="tab==='list'" :class="{active:tab==='list'}" data-tab="list" @click="tab='list'">{{t('Bản sao lưu','Backups')}}</button><button type="button" role="tab" :aria-selected="tab==='schedule'" :class="{active:tab==='schedule'}" data-tab="schedule" @click="tab='schedule'">{{t('Lịch sao lưu','Scheduled backups')}}</button></div>
  <p v-if="!tenant" class="notice">{{t('Chọn khách hàng để xem sao lưu.','Select a customer to see backups.')}}</p>
  <template v-if="tenant && tab==='list'">
   <div class="actions" data-role="toolbar"><button type="button" data-action="backup-now" :disabled="busy||!websites.length" @click="openDialog('backup')">{{t('Sao lưu ngay','Back Up Now')}}</button><button type="button" :disabled="busy" @click="reload">{{t('Làm mới','Refresh')}}</button></div>
   <div class="fields">
    <label>Website<select v-model="filters.siteId"><option value="">{{t('Tất cả','All')}}</option><option v-for="w in websites" :key="w.siteId" :value="w.siteId">{{w.hostname||w.siteName}}</option></select></label>
    <label>{{t('Loại','Type')}}<select v-model="filters.origin"><option value="">{{t('Tất cả','All')}}</option><option value="manual">{{originLabel('manual',lang)}}</option><option value="scheduled">{{originLabel('scheduled',lang)}}</option><option value="pre-restore">{{originLabel('pre-restore',lang)}}</option></select></label>
    <label>{{t('Trạng thái','Status')}}<select v-model="filters.status"><option value="">{{t('Tất cả','All')}}</option><option v-for="s in ['ready','queued','running','busy','needsAttention','expiring']" :key="s" :value="s">{{statusLabel(s,lang)}}</option></select></label>
   </div>
   <p v-if="notice" class="notice" role="status">{{notice}}</p>
   <p v-if="error" role="alert">{{error}}</p>
   <p v-if="loaded && !rows.length" class="notice" data-role="empty">{{t('Chưa có bản sao lưu nào. Bấm "Sao lưu ngay" hoặc đặt lịch sao lưu.','No backups yet. Press "Back Up Now" or set a schedule.')}}</p>
   <div v-if="shown.length" class="table-wrap"><table data-role="backup-list"><thead><tr><th>{{t('Ngày tạo','Created')}}</th><th>Website</th><th>{{t('Loại','Type')}}</th><th>{{t('Phạm vi','Scope')}}</th><th>{{t('Kích thước','Size')}}</th><th>{{t('Trạng thái','Status')}}</th><th>{{t('Giữ đến','Keep until')}}</th><th>{{t('Thao tác','Actions')}}</th></tr></thead>
    <tbody><template v-for="r in shown" :key="r.backupId"><tr :data-status="statusOf(r)"><td>{{when(r.createdUtc)}}</td><td>{{r.hostname}}</td><td>{{originLabel(r.origin,lang)}}</td><td>{{r.scope}}</td><td>{{formatBytes(r.totalSizeBytes)}}</td><td>{{statusLabel(statusOf(r),lang)}}<span v-if="r.lastErrorCode && statusOf(r)!=='ready'"> · {{r.lastErrorCode}}</span></td><td>{{when(r.retentionUntilUtc)}}</td>
     <td><div class="actions"><button type="button" :disabled="busy" @click="showItems(r)">{{t('Chi tiết','Details')}}</button><button v-if="canRestore(r)" type="button" data-action="restore" :disabled="busy" @click="openDialog('restore',r)">{{t('Khôi phục','Restore')}}</button><button v-if="canDownload(r)" type="button" data-action="download" :disabled="busy" @click="download(r)">{{t('Tải về','Download')}}</button><button v-if="canDelete(r)" type="button" data-action="delete" :disabled="busy" @click="openDialog('delete',r)">{{t('Xóa','Delete')}}</button></div></td></tr>
     <tr v-if="itemsFor===r.backupId"><td colspan="8"><ul data-role="items"><li v-for="i in items" :key="i.itemId">{{i.kind==='files'?t('Tệp website','Website files'):t('Cơ sở dữ liệu','Database')}}<span v-if="i.engine"> ({{i.engine}})</span> · {{formatBytes(i.sizeBytes)}} · {{i.state}}<span v-if="i.errorCode"> · {{i.errorCode}}</span></li></ul></td></tr></template></tbody></table></div>
   <p class="notice" data-role="scope-note">{{t('Sao lưu ESC gồm tệp website và cơ sở dữ liệu. Thư (mail) và cấu hình IIS không nằm trong bản sao lưu.','ESC backups contain website files and databases. Mail and IIS configuration are not part of a backup.')}}</p>

   <div v-if="dialog==='backup'" class="dialog" role="dialog" aria-modal="true" data-dialog="backup"><h3>{{t('Sao lưu ngay','Back Up Now')}}</h3>
    <div class="fields">
     <label>{{t('Đối tượng','Target')}}<select v-model="nowForm.target"><option value="website">Website</option><option value="subscription" :disabled="!manage||!activeSubs.length">{{t('Cả thuê bao','Whole subscription')}}</option></select></label>
     <label v-if="nowForm.target==='website'">Website<select v-model="nowForm.siteId"><option value="">—</option><option v-for="w in websites" :key="w.siteId" :value="w.siteId">{{w.hostname||w.siteName}}</option></select></label>
     <label v-else>{{t('Thuê bao','Subscription')}}<select v-model="nowForm.subscriptionId"><option value="">—</option><option v-for="s in activeSubs" :key="s.subscriptionId" :value="s.subscriptionId">{{s.displayName||s.planName||s.subscriptionId}}</option></select></label>
     <label>{{t('Nội dung','Content')}}<select v-model="nowForm.scope"><option value="full">{{t('Đầy đủ (tệp + cơ sở dữ liệu)','Full (files + databases)')}}</option><option value="files">{{t('Chỉ tệp website','Website files only')}}</option><option value="databases">{{t('Chỉ cơ sở dữ liệu','Databases only')}}</option></select></label>
     <label>{{t('Giữ lại (ngày)','Keep for (days)')}}<input type="number" min="1" max="90" v-model.number="nowForm.retentionDays"></label>
    </div>
    <ul v-if="subResult.length" data-role="subscription-result"><li v-for="o in subResult" :key="o.siteId">{{o.hostname}} — {{outcomeLabel(o.status,lang)}}</li></ul>
    <div class="actions"><button type="button" data-action="confirm-backup" :disabled="busy||!!backupNowError(nowForm)" @click="submitBackupNow">{{t('Sao lưu','Back up')}}</button><button type="button" @click="closeDialog">{{t('Đóng','Close')}}</button></div></div>

   <div v-if="dialog==='restore' && target" class="dialog" role="dialog" aria-modal="true" data-dialog="restore"><h3>{{t('Khôi phục từ bản sao lưu','Restore from backup')}}</h3>
    <p>{{target.hostname}} · {{when(target.createdUtc)}} · {{originLabel(target.origin,lang)}}</p>
    <fieldset><legend>{{t('Thành phần cần khôi phục','Components to restore')}}</legend>
     <label><input type="radio" value="all" v-model="restoreChoice" :disabled="!options[0].enabled"> {{t('Tất cả thành phần có trong bản sao lưu','Everything in the backup')}}</label>
     <label><input type="radio" value="files" v-model="restoreChoice" :disabled="!options[1].enabled"> {{t('Chỉ tệp website','Website files only')}}</label>
     <label><input type="radio" value="databases" v-model="restoreChoice" :disabled="!options[2].enabled"> {{t('Chỉ cơ sở dữ liệu','Databases only')}}</label>
    </fieldset>
    <p v-if="!manage" class="notice">{{t('Chọn riêng từng thành phần đang tắt (ESC_PANEL_BACKUP_MANAGE=1 để bật).','Choosing a single component is off (set ESC_PANEL_BACKUP_MANAGE=1).')}}</p>
    <p class="notice" data-role="restore-warning">{{t('Dữ liệu hiện tại của các thành phần được chọn sẽ bị thay thế bằng dữ liệu trong bản sao lưu và website có thể gián đoạn trong lúc chuyển đổi.','The current data of the chosen components will be replaced by the backup, and the website may be interrupted during cutover.')}} <span v-if="manage">{{t('Hệ thống tự tạo bản sao lưu an toàn (giữ 7 ngày) trước; nếu bản này lỗi, khôi phục bị hủy và website không đổi.','A safety copy (kept 7 days) is taken first; if it fails the restore is cancelled and the website is unchanged.')}}</span></p>
    <label>{{t('Gõ lại tên website để xác nhận','Type the website name to confirm')}}<input v-model="typed" autocomplete="off" :placeholder="target.hostname" data-role="confirm-text"></label>
    <label><input type="checkbox" v-model="ticked" data-role="confirm-check"> {{t('Tôi hiểu dữ liệu hiện tại sẽ bị thay thế.','I understand the current data will be replaced.')}}</label>
    <div class="actions"><button type="button" data-action="confirm-restore" :disabled="busy||!confirmOk" @click="submitRestore">{{t('Khôi phục','Restore')}}</button><button type="button" @click="closeDialog">{{t('Hủy','Cancel')}}</button></div></div>

   <div v-if="dialog==='delete' && target" class="dialog" role="dialog" aria-modal="true" data-dialog="delete"><h3>{{t('Xóa bản sao lưu','Delete backup')}}</h3>
    <p>{{target.hostname}} · {{when(target.createdUtc)}} · {{originLabel(target.origin,lang)}}</p>
    <p class="notice" data-role="delete-warning">{{t('Bản sao lưu hết hạn ngay, không thể khôi phục hoặc tải về nữa và tệp bị xóa khỏi kho lưu trữ. Không hoàn tác được.','The backup expires now, can no longer be restored or downloaded, and its files are removed from storage. This cannot be undone.')}}</p>
    <label>{{t('Gõ lại tên website để xác nhận','Type the website name to confirm')}}<input v-model="typed" autocomplete="off" :placeholder="target.hostname" data-role="confirm-text"></label>
    <label><input type="checkbox" v-model="ticked" data-role="confirm-check"> {{t('Tôi xác nhận xóa bản sao lưu này.','I confirm deleting this backup.')}}</label>
    <div class="actions"><button type="button" data-action="confirm-delete" :disabled="busy||!confirmOk" @click="submitDelete">{{t('Xóa','Delete')}}</button><button type="button" @click="closeDialog">{{t('Hủy','Cancel')}}</button></div></div>
  </template>

  <template v-if="tenant && tab==='schedule'">
   <p class="notice">{{t('Lịch chạy theo giờ UTC. Mỗi website có lịch riêng; "Giữ tối đa" xóa các bản theo lịch cũ hơn khi có bản mới (không đụng tới bản thủ công).','Schedules run on UTC time. Each website has its own schedule; "Keep at most" expires older scheduled backups when a new one starts (manual backups are never touched).')}}</p>
   <div class="fields"><label>Website<select v-model="schedSite"><option value="">—</option><option v-for="w in websites" :key="w.siteId" :value="w.siteId">{{w.hostname||w.siteName}}</option></select></label></div>
   <form v-if="schedSite" @submit.prevent="saveSchedule" data-role="schedule-form">
    <p v-if="schedInherited" class="notice">{{t('Đang dùng lịch mặc định của quản trị viên; lưu ở đây sẽ thành lịch riêng.','Using the administrator default; saving here makes it this website\\'s own schedule.')}}</p>
    <div class="fields">
     <label>{{t('Nội dung','Content')}}<select v-model="sched.scope"><option value="full">{{t('Đầy đủ','Full')}}</option><option value="files">{{t('Chỉ tệp','Files')}}</option><option value="databases">{{t('Chỉ cơ sở dữ liệu','Databases')}}</option></select></label>
     <label>{{t('Chu kỳ','Repeat')}}<select v-model="sched.cadence"><option value="daily">{{t('Hàng ngày','Daily')}}</option><option value="weekly">{{t('Hàng tuần','Weekly')}}</option></select></label>
     <label v-if="sched.cadence==='weekly'">{{t('Thứ','Day')}}<select v-model.number="sched.dayOfWeek"><option :value="0">Sun</option><option :value="1">Mon</option><option :value="2">Tue</option><option :value="3">Wed</option><option :value="4">Thu</option><option :value="5">Fri</option><option :value="6">Sat</option></select></label>
     <label>{{t('Giờ (UTC)','Time (UTC)')}}<input type="time" v-model="sched.timeUtc" required></label>
     <label>{{t('Giữ lại (ngày)','Keep for (days)')}}<input type="number" min="1" max="90" v-model.number="sched.retentionDays" required></label>
     <label v-if="manage">{{t('Giữ tối đa (số bản)','Keep at most (copies)')}}<input type="number" min="1" max="60" v-model="sched.keepCount" :placeholder="t('Không giới hạn','No limit')" data-role="keep-count"></label>
    </div>
    <label><input type="checkbox" v-model="sched.enabled"> {{t('Bật sao lưu theo lịch','Enable scheduled backup')}}</label>
    <p v-if="schedNext && sched.enabled">{{t('Lần chạy kế tiếp','Next run')}}: {{when(schedNext)}}</p>
    <button :disabled="busy||!!schedInvalid">{{t('Lưu lịch','Save schedule')}}</button>
   </form>
   <p v-if="notice" class="notice" role="status">{{notice}}</p>
   <p v-if="error" role="alert">{{error}}</p>
  </template>
 </section>`
};
