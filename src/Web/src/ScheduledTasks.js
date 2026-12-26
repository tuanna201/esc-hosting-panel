import { computed, onMounted, onUnmounted, ref, watch } from 'vue';
import { DAY_NAMES, bodyFromForm, describeSchedule, emptyForm, exitMessage, formError, formFromTask, statusLabel, syncLabel, taskError, toCron } from './scheduleHelpers.js';

// Plesk-style "Tác vụ định kỳ" (Scheduled Tasks) for one website. The Agent registers each task in Windows Task Scheduler under the
// website's own local account; only "HTTP GET to the site" and "PHP script of the site" exist, never an arbitrary command.
// "Run now", weekly/monthly schedules, run history and failure e-mails appear only when the server says manage:true (ESC_PANEL_TASK_MANAGER=1).
export default {
 props: ['token', 'tenant', 'siteId', 'lang'],
 setup(props) {
  const t = (vi, en) => (props.lang === 'vi' ? vi : en);
  const tasks = ref([]), syncState = ref('none'), manage = ref(false), busy = ref(false), error = ref(''), notice = ref('');
  const selected = ref([]), form = ref(null), editId = ref(''), logTask = ref(null), runs = ref([]), runsBusy = ref(false);
  const controller = new AbortController();
  onUnmounted(() => controller.abort());
  const base = () => '/api/v1/tenants/' + encodeURIComponent(props.tenant) + '/websites/' + encodeURIComponent(props.siteId) + '/scheduled-tasks';
  const headers = () => ({ Authorization: 'Bearer ' + props.token, 'Content-Type': 'application/json' });
  async function get(url) { const r = await fetch(url, { headers: headers(), cache: 'no-store', signal: controller.signal }); if (!r.ok) throw r.status; return r.json(); }
  async function load() {
   tasks.value = []; selected.value = []; if (!props.tenant || !props.siteId) return;
   try {
    const [list, state, features] = await Promise.all([get(base()), get(base() + '/state').catch(() => ({ syncState: 'none' })), get('/api/v1/scheduled-tasks/features').catch(() => ({ manage: false }))]);
    tasks.value = list; syncState.value = state.syncState; manage.value = !!features.manage; error.value = '';
   } catch (e) { if (e?.name !== 'AbortError') error.value = taskError(typeof e === 'number' ? e : 0, props.lang); }
  }
  async function call(method, url, body) {
   if (busy.value) return false;
   busy.value = true; error.value = ''; notice.value = '';
   try {
    const r = await fetch(url, { method, headers: headers(), cache: 'no-store', body: body ? JSON.stringify(body) : undefined });
    if (!r.ok) { error.value = taskError(r.status, props.lang); return false; }
    return true;
   } catch { error.value = taskError(0, props.lang); return false; }
   finally { busy.value = false; }
  }
  const chosen = computed(() => tasks.value.filter(x => selected.value.includes(x.taskId)));
  const allSelected = computed(() => tasks.value.length > 0 && selected.value.length === tasks.value.length);
  const toggleAll = () => { selected.value = allSelected.value ? [] : tasks.value.map(x => x.taskId); };
  const openAdd = () => { form.value = emptyForm(); editId.value = ''; error.value = ''; };
  const openEdit = task => { form.value = formFromTask(task); editId.value = task.taskId; error.value = ''; };
  const closeForm = () => { form.value = null; editId.value = ''; };
  const formProblem = computed(() => (form.value ? formError(form.value, manage.value, props.lang) : ''));
  // Keep the cron box in step with the other modes, so switching to "cron" shows what was chosen.
  function modeChanged() {
   const f = form.value; if (!f || f.mode === 'cron') return;
   const s = bodyFromForm(f, true); if (s.scheduleKind && !formError({ ...f }, true, 'en').includes('schedule')) f.cron = toCron(s.scheduleKind, s.scheduleValue);
  }
  async function save() {
   const problem = formProblem.value; if (problem) { error.value = problem; return; }
   const body = bodyFromForm(form.value, manage.value);
   const ok = editId.value ? await call('PUT', base() + '/' + editId.value, body) : await call('POST', base(), body);
   if (ok) { closeForm(); notice.value = t('Đã lưu. Agent sẽ áp dụng lịch lên máy chủ trong ít phút.', 'Saved. The Agent will apply the schedule on the server shortly.'); await load(); }
  }
  async function setEnabled(list, enabled) {
   for (const task of list) {
    const body = { name: task.name, actionKind: task.actionKind, actionValue: task.actionValue, scheduleKind: task.scheduleKind, scheduleValue: task.scheduleValue, enabled, notifyOnFailure: task.notifyOnFailure, notifyEmail: task.notifyEmail };
    if (!(await call('PUT', base() + '/' + task.taskId, body))) break;
   }
   await load();
  }
  async function removeSelected() {
   const list = chosen.value; if (!list.length) return;
   if (!window.confirm(t(`Xóa ${list.length} tác vụ đã chọn? Tác vụ sẽ bị gỡ khỏi máy chủ.`, `Delete the ${list.length} selected task(s)? They are removed from the server.`))) return;
   for (const task of list) if (!(await call('DELETE', base() + '/' + task.taskId))) break;
   await load();
  }
  async function runNow(task) {
   if (await call('POST', base() + '/' + task.taskId + '/run')) notice.value = t('Đã gửi lệnh chạy ngay. Bấm "Làm mới trạng thái" sau ít phút để xem kết quả.', 'Run request sent. Press "Refresh status" in a few minutes to see the result.');
  }
  async function refreshStatus() {
   if (await call('POST', base() + '/refresh')) notice.value = t('Đã yêu cầu Agent đọc trạng thái. Tải lại danh sách sau ít phút.', 'Asked the Agent to read the status. Reload the list in a few minutes.');
  }
  async function openLog(task) {
   logTask.value = task; runs.value = []; if (!manage.value) return;
   runsBusy.value = true;
   try { runs.value = await get(base() + '/' + task.taskId + '/runs'); } catch { error.value = taskError(0, props.lang); } finally { runsBusy.value = false; }
  }
  const fmt = v => (v ? new Date(v).toLocaleString(props.lang === 'vi' ? 'vi-VN' : 'en-US') : '—');
  onMounted(load);
  watch(() => [props.tenant, props.siteId], load);
  return { t, tasks, syncState, manage, busy, error, notice, selected, chosen, allSelected, toggleAll, form, editId, formProblem, openAdd, openEdit, closeForm, modeChanged, save,
   setEnabled, removeSelected, runNow, refreshStatus, load, logTask, runs, runsBusy, openLog, fmt, DAY_NAMES, describeSchedule, statusLabel, syncLabel, exitMessage, toCron };
 },
 template: `<div class="scheduled-tasks">
  <p class="notice">{{t('Mỗi tác vụ chạy dưới tài khoản Windows riêng của website, chỉ có hai loại: gọi một địa chỉ (HTTP GET) trên website hoặc chạy một tệp PHP của website. Giờ là giờ của máy chủ. Lịch tối thiểu mỗi 5 phút.','Each task runs under the website\\'s own Windows account and has only two types: call an address (HTTP GET) on the website or run a PHP script of the website. Times are the server clock. The shortest interval is 5 minutes.')}}</p>
  <p role="status">{{t('Trạng thái đồng bộ lên máy chủ','Sync state on the server')}}: <strong>{{syncLabel(syncState,lang)}}</strong></p>
  <div class="plesk-toolbar">
   <button type="button" :disabled="busy||!siteId" @click="openAdd">{{t('Thêm tác vụ','Add task')}}</button>
   <button v-if="manage" type="button" :disabled="busy||chosen.length!==1||!chosen[0].enabled" @click="runNow(chosen[0])">{{t('Chạy ngay','Run now')}}</button>
   <button type="button" :disabled="busy||!chosen.length" @click="setEnabled(chosen,true)">{{t('Bật','Enable')}}</button>
   <button type="button" :disabled="busy||!chosen.length" @click="setEnabled(chosen,false)">{{t('Tắt','Disable')}}</button>
   <button type="button" :disabled="busy||!chosen.length" @click="removeSelected">{{t('Xóa','Delete')}}</button>
   <button v-if="manage" type="button" :disabled="busy||!siteId" @click="refreshStatus">{{t('Làm mới trạng thái','Refresh status')}}</button>
   <button type="button" :disabled="busy||!siteId" @click="load">{{t('Tải lại','Reload')}}</button>
  </div>
  <p v-if="notice" role="status">{{notice}}</p>
  <p v-if="error" role="alert">{{error}}</p>
  <form v-if="form" class="task-form" @submit.prevent="save">
   <h3>{{editId?t('Sửa tác vụ','Edit task'):t('Thêm tác vụ','Add task')}}</h3>
   <div class="fields">
    <label>{{t('Tên tác vụ','Task name')}}<input v-model="form.name" maxlength="96" required></label>
    <label>{{t('Loại tác vụ','Task type')}}<select v-model="form.actionKind" @change="form.actionValue=form.actionKind==='httpGet'?'/':'cron.php'"><option value="httpGet">{{t('Gọi địa chỉ trên website (HTTP GET)','Call an address on the website (HTTP GET)')}}</option><option value="phpScript">{{t('Chạy tệp PHP','Run a PHP script')}}</option></select></label>
    <label>{{form.actionKind==='httpGet'?t('Đường dẫn (vd /cron.php)','Path (e.g. /cron.php)'):t('Tệp PHP trong website (vd cron/job.php)','PHP script in the website (e.g. cron/job.php)')}}<input v-model="form.actionValue" maxlength="512" required></label>
   </div>
   <fieldset class="task-schedule"><legend>{{t('Lịch chạy','Schedule')}}</legend>
    <div class="fields">
     <label>{{t('Chạy','Run')}}<select v-model="form.mode" @change="modeChanged">
      <option value="minutes">{{t('Mỗi N phút','Every N minutes')}}</option><option value="hourly">{{t('Hàng giờ','Hourly')}}</option><option value="daily">{{t('Hàng ngày','Daily')}}</option>
      <option v-if="manage" value="weekly">{{t('Hàng tuần','Weekly')}}</option><option v-if="manage" value="monthly">{{t('Hàng tháng','Monthly')}}</option><option value="cron">{{t('Biểu thức cron','Cron expression')}}</option></select></label>
     <label v-if="form.mode==='minutes'">{{t('Số phút (5–1440)','Minutes (5–1440)')}}<input type="number" min="5" max="1440" v-model.number="form.minutes" @input="modeChanged"></label>
     <label v-if="form.mode==='hourly'">{{t('Vào phút thứ (0–59)','At minute (0–59)')}}<input type="number" min="0" max="59" v-model.number="form.minute" @input="modeChanged"></label>
     <label v-if="form.mode==='weekly'">{{t('Thứ','Weekday')}}<select v-model.number="form.weekday" @change="modeChanged"><option v-for="(d,i) in DAY_NAMES" :key="i" :value="i">{{lang==='vi'?d[0]:d[1]}}</option></select></label>
     <label v-if="form.mode==='monthly'">{{t('Ngày trong tháng (1–28)','Day of month (1–28)')}}<input type="number" min="1" max="28" v-model.number="form.monthDay" @input="modeChanged"></label>
     <label v-if="['daily','weekly','monthly'].includes(form.mode)">{{t('Giờ (giờ máy chủ)','Time (server clock)')}}<input type="time" v-model="form.time" @input="modeChanged"></label>
     <label v-if="form.mode==='cron'">{{t('Cron: phút giờ ngày tháng thứ','Cron: minute hour day month weekday')}}<input v-model="form.cron" maxlength="64" placeholder="0 3 * * *"></label>
    </div>
   </fieldset>
   <fieldset class="task-notify"><legend>{{t('Thông báo','Notifications')}}</legend>
    <label class="inline"><input type="checkbox" v-model="form.notifyOnFailure">{{t('Gửi email khi tác vụ lỗi','E-mail me when the task fails')}}</label>
    <label v-if="form.notifyOnFailure">{{t('Email nhận thông báo','Notification e-mail')}}<input type="email" v-model="form.notifyEmail" maxlength="254" autocomplete="off"></label>
    <p v-if="form.notifyOnFailure&&!manage" class="notice">{{t('Email lỗi chỉ được gửi khi tính năng quản lý tác vụ được bật trên máy chủ; cấu hình được lưu sẵn.','Failure e-mails are sent only when task management is enabled on the server; the setting is saved meanwhile.')}}</p>
   </fieldset>
   <label class="inline"><input type="checkbox" v-model="form.enabled">{{t('Bật tác vụ','Task enabled')}}</label>
   <p v-if="formProblem" class="notice" role="note">{{formProblem}}</p>
   <div class="actions"><button :disabled="busy||!!formProblem">{{t('Lưu','Save')}}</button><button type="button" :disabled="busy" @click="closeForm">{{t('Hủy','Cancel')}}</button></div>
  </form>
  <div class="table-wrap customer-table" v-if="tasks.length"><table>
   <thead><tr><th class="chk"><input type="checkbox" :checked="allSelected" @change="toggleAll" :aria-label="t('Chọn tất cả','Select all')"></th>
    <th>{{t('Tác vụ','Task')}}</th><th>{{t('Loại','Type')}}</th><th>{{t('Lịch','Schedule')}}</th><th>{{t('Lần chạy cuối','Last run')}}</th><th>{{t('Kết quả','Result')}}</th><th>{{t('Trạng thái','State')}}</th><th></th></tr></thead>
   <tbody><tr v-for="x in tasks" :key="x.taskId">
    <td class="chk"><input type="checkbox" v-model="selected" :value="x.taskId"></td>
    <td><button type="button" class="linklike" @click="openEdit(x)">{{x.name}}</button><div class="muted"><code>{{x.actionValue}}</code></div></td>
    <td>{{x.actionKind==='httpGet'?'HTTP GET':'PHP'}}</td>
    <td>{{describeSchedule(x.scheduleKind,x.scheduleValue,lang)}}<div class="muted"><code>{{toCron(x.scheduleKind,x.scheduleValue)}}</code></div></td>
    <td>{{fmt(x.lastRunUtc)}}</td>
    <td><span :class="'task-result '+(x.lastStatus||'none')">{{statusLabel(x.lastStatus,lang)}}</span><div v-if="x.lastStatus==='failed'" class="muted">{{exitMessage(x.lastExitCode,lang)}}</div></td>
    <td><span :class="'plesk-state '+(x.enabled?'on':'off')" aria-hidden="true">{{x.enabled?'✓':'‖'}}</span>{{x.enabled?t('Đang bật','Enabled'):t('Đã tắt','Disabled')}}</td>
    <td><button type="button" class="linklike" @click="openLog(x)">{{t('Nhật ký','Log')}}</button></td></tr></tbody></table></div>
  <p v-else-if="siteId">{{t('Chưa có tác vụ định kỳ nào. Bấm “Thêm tác vụ” để tạo.','No scheduled tasks yet. Press “Add task” to create one.')}}</p>
  <div v-if="logTask" class="task-log"><h3>{{t('Nhật ký chạy','Run log')}}: {{logTask.name}} <button type="button" class="linklike" @click="logTask=null">{{t('Đóng','Close')}}</button></h3>
   <p v-if="!manage" class="notice">{{t('Nhật ký chạy sẽ có khi tính năng quản lý tác vụ được bật trên máy chủ. Hiện chỉ biết cấu hình đã lưu.','The run log is available once task management is enabled on the server. Only the saved definition is known for now.')}}</p>
   <p v-else-if="runsBusy">…</p>
   <p v-else-if="!runs.length">{{t('Chưa ghi nhận lần chạy nào. Bấm “Làm mới trạng thái” để Agent đọc kết quả từ máy chủ.','No runs recorded yet. Press “Refresh status” so the Agent reads the results from the server.')}}</p>
   <div v-else class="table-wrap"><table><thead><tr><th>{{t('Bắt đầu','Started')}}</th><th>{{t('Kết quả','Result')}}</th><th>{{t('Nguồn','Trigger')}}</th><th>{{t('Chi tiết','Details')}}</th></tr></thead>
    <tbody><tr v-for="r in runs" :key="r.runId"><td>{{fmt(r.startedUtc)}}</td><td><span :class="'task-result '+r.status">{{statusLabel(r.status,lang)}}</span></td><td>{{r.trigger==='manual'?t('Chạy ngay','Run now'):t('Theo lịch','Scheduled')}}</td><td>{{r.status==='failed'?exitMessage(r.exitCode,lang):'—'}}</td></tr></tbody></table></div>
   <p class="notice">{{t('Panel ghi lại thời điểm và mã kết quả của mỗi lần chạy; nội dung đầu ra của tác vụ không được lưu.','The panel records when each run happened and its result code; the output of the task itself is not stored.')}}</p></div>
 </div>`
};
