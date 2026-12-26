// Pure helpers for the Plesk-style "Tác vụ định kỳ" page: schedule <-> cron, descriptions, validation, labels.
// The server stores five schedule kinds. interval "N" minutes (5..1440), hourly "M", daily "HH:mm" always work;
// weekly "D HH:mm" (D=0 Sunday..6) and monthly "D HH:mm" (D=1..28) need ESC_PANEL_TASK_MANAGER=1 on the server.
// Times are the clock of the Windows server that runs the task.
export const DAY_NAMES = [['Chủ nhật', 'Sunday'], ['Thứ hai', 'Monday'], ['Thứ ba', 'Tuesday'], ['Thứ tư', 'Wednesday'], ['Thứ năm', 'Thursday'], ['Thứ sáu', 'Friday'], ['Thứ bảy', 'Saturday']];
const pad = n => String(n).padStart(2, '0');
const L = (lang, vi, en) => (lang === 'vi' ? vi : en);

export function validSchedule(kind, value, extended = false) {
 if (typeof value !== 'string' || !value || value.length > 64) return false;
 if (kind === 'interval') return /^\d+$/.test(value) && +value >= 5 && +value <= 1440;
 if (kind === 'hourly') return /^\d+$/.test(value) && +value <= 59;
 if (kind === 'daily') return /^([01]\d|2[0-3]):[0-5]\d$/.test(value);
 if (kind === 'weekly' || kind === 'monthly') {
  if (!extended) return false;
  const m = /^(\d+) (([01]\d|2[0-3]):[0-5]\d)$/.exec(value);
  if (!m) return false;
  const d = +m[1];
  return kind === 'weekly' ? d <= 6 : d >= 1 && d <= 28;
 }
 return false;
}

// Five-field cron -> a schedule the Agent can really register, or an error explaining what is supported.
export function parseCron(text, extended = false) {
 const parts = String(text || '').trim().split(/\s+/);
 const bad = { error: 'unsupported' };
 if (parts.length !== 5) return { error: 'fields' };
 const [mi, ho, dom, mon, dow] = parts;
 const num = (s, lo, hi) => /^\d+$/.test(s) && +s >= lo && +s <= hi;
 if (mon !== '*') return bad;
 let r;
 if (dom === '*' && dow === '*') {
  const everyMin = /^\*\/(\d+)$/.exec(mi);
  const everyHour = /^\*\/(\d+)$/.exec(ho);
  if (everyMin && ho === '*') r = { kind: 'interval', value: String(+everyMin[1]) };
  else if (mi === '0' && everyHour) r = { kind: 'interval', value: String(+everyHour[1] * 60) };
  else if (num(mi, 0, 59) && ho === '*') r = { kind: 'hourly', value: String(+mi) };
  else if (num(mi, 0, 59) && num(ho, 0, 23)) r = { kind: 'daily', value: pad(+ho) + ':' + pad(+mi) };
 } else if (num(mi, 0, 59) && num(ho, 0, 23) && dom === '*' && /^[0-7]$/.test(dow)) r = { kind: 'weekly', value: (+dow % 7) + ' ' + pad(+ho) + ':' + pad(+mi) };
 else if (num(mi, 0, 59) && num(ho, 0, 23) && num(dom, 1, 28) && dow === '*') r = { kind: 'monthly', value: +dom + ' ' + pad(+ho) + ':' + pad(+mi) };
 if (!r || !validSchedule(r.kind, r.value, extended)) return r && !extended && (r.kind === 'weekly' || r.kind === 'monthly') ? { error: 'extended' } : bad;
 return r;
}
export function toCron(kind, value) {
 if (kind === 'interval') { const n = +value; return n % 60 === 0 && n < 1440 ? `0 */${n / 60} * * *` : n === 1440 ? '0 0 * * *' : `*/${n} * * * *`; }
 if (kind === 'hourly') return `${+value} * * * *`;
 const t = (v) => { const [h, m] = v.split(':'); return `${+m} ${+h}`; };
 if (kind === 'daily') return `${t(value)} * * *`;
 if (kind === 'weekly') { const [d, v] = value.split(' '); return `${t(v)} * * ${d}`; }
 if (kind === 'monthly') { const [d, v] = value.split(' '); return `${t(v)} ${d} * *`; }
 return '';
}
export function describeSchedule(kind, value, lang) {
 if (kind === 'interval') { const n = +value; return n % 60 === 0 ? L(lang, `Mỗi ${n / 60} giờ`, `Every ${n / 60} hour(s)`) : L(lang, `Mỗi ${n} phút`, `Every ${n} minutes`); }
 if (kind === 'hourly') return L(lang, `Hàng giờ, phút thứ ${pad(+value)}`, `Hourly at minute ${pad(+value)}`);
 if (kind === 'daily') return L(lang, `Hàng ngày lúc ${value}`, `Daily at ${value}`);
 if (kind === 'weekly') { const [d, t] = value.split(' '); return L(lang, `Hàng tuần, ${DAY_NAMES[+d][0]} lúc ${t}`, `Weekly on ${DAY_NAMES[+d][1]} at ${t}`); }
 if (kind === 'monthly') { const [d, t] = value.split(' '); return L(lang, `Hàng tháng, ngày ${d} lúc ${t}`, `Monthly on day ${d} at ${t}`); }
 return kind + ' ' + value;
}

// Form <-> schedule. Modes: minutes, hourly, daily, weekly, monthly, cron.
export const emptyForm = () => ({ name: '', actionKind: 'httpGet', actionValue: '/', mode: 'daily', minutes: 15, minute: 0, time: '03:00', weekday: 1, monthDay: 1, cron: '0 3 * * *', enabled: true, notifyOnFailure: false, notifyEmail: '' });
export function formFromTask(t) {
 const f = { ...emptyForm(), name: t.name, actionKind: t.actionKind, actionValue: t.actionValue, enabled: !!t.enabled, notifyOnFailure: !!t.notifyOnFailure, notifyEmail: t.notifyEmail || '' };
 if (t.scheduleKind === 'interval') { f.mode = 'minutes'; f.minutes = +t.scheduleValue; }
 else if (t.scheduleKind === 'hourly') { f.mode = 'hourly'; f.minute = +t.scheduleValue; }
 else if (t.scheduleKind === 'daily') { f.mode = 'daily'; f.time = t.scheduleValue; }
 else if (t.scheduleKind === 'weekly') { const [d, tm] = t.scheduleValue.split(' '); f.mode = 'weekly'; f.weekday = +d; f.time = tm; }
 else if (t.scheduleKind === 'monthly') { const [d, tm] = t.scheduleValue.split(' '); f.mode = 'monthly'; f.monthDay = +d; f.time = tm; }
 f.cron = toCron(t.scheduleKind, t.scheduleValue);
 return f;
}
export function scheduleFromForm(f, extended = false) {
 let r;
 if (f.mode === 'minutes') r = { kind: 'interval', value: String(Math.trunc(+f.minutes)) };
 else if (f.mode === 'hourly') r = { kind: 'hourly', value: String(Math.trunc(+f.minute)) };
 else if (f.mode === 'daily') r = { kind: 'daily', value: f.time };
 else if (f.mode === 'weekly') r = { kind: 'weekly', value: Math.trunc(+f.weekday) + ' ' + f.time };
 else if (f.mode === 'monthly') r = { kind: 'monthly', value: Math.trunc(+f.monthDay) + ' ' + f.time };
 else { r = parseCron(f.cron, extended); if (r.error) return r; }
 return validSchedule(r.kind, r.value, extended) ? r : { error: r.kind === 'weekly' || r.kind === 'monthly' ? 'extended' : 'invalid' };
}
export function validTarget(kind, value) {
 if (kind === 'httpGet') return typeof value === 'string' && /^\/[A-Za-z0-9/_.-]{0,511}$/.test(value);
 return typeof value === 'string' && value.length <= 512 && /\.php$/i.test(value) && !value.startsWith('/') && !value.includes('\\') && !value.includes(':') && value.split('/').every(p => p && p !== '.' && p !== '..');
}
export const validEmail = v => typeof v === 'string' && v.length <= 254 && /^[^\s@<>,;"]{1,64}@[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)+$/.test(v);
export function formError(f, extended, lang) {
 if (!f.name.trim() || f.name.length > 96) return L(lang, 'Nhập tên tác vụ (tối đa 96 ký tự).', 'Enter a task name (up to 96 characters).');
 if (!validTarget(f.actionKind, f.actionValue)) return f.actionKind === 'httpGet'
  ? L(lang, 'Đường dẫn HTTP phải bắt đầu bằng / và chỉ gồm chữ, số, / _ . -', 'The HTTP path must start with / and use only letters, digits and / _ . -')
  : L(lang, 'Tệp PHP là đường dẫn tương đối trong thư mục website và kết thúc bằng .php (không có .. hoặc ổ đĩa).', 'The PHP script is a path relative to the website ending in .php (no .. or drive letters).');
 const s = scheduleFromForm(f, extended);
 if (s.error === 'fields') return L(lang, 'Biểu thức cron cần đúng 5 trường: phút giờ ngày tháng thứ.', 'A cron expression needs exactly 5 fields: minute hour day month weekday.');
 if (s.error === 'extended') return L(lang, 'Lịch hàng tuần / hàng tháng chưa được bật trên máy chủ này.', 'Weekly / monthly schedules are not enabled on this server.');
 if (s.error === 'unsupported') return L(lang, 'Biểu thức cron này chưa được hỗ trợ. Hỗ trợ: */N * * * * (N từ 5), 0 */H * * *, M * * * *, M H * * *, M H * * thứ, M H ngày * *.', 'This cron expression is not supported. Supported: */N * * * * (N from 5), 0 */H * * *, M * * * *, M H * * *, M H * * weekday, M H day * *.');
 if (s.error) return L(lang, 'Lịch chưa hợp lệ (tối thiểu mỗi 5 phút).', 'The schedule is not valid (at least every 5 minutes).');
 if (f.notifyOnFailure && !validEmail(f.notifyEmail)) return L(lang, 'Nhập email hợp lệ để nhận thông báo lỗi.', 'Enter a valid e-mail address for failure notices.');
 return '';
}
export function bodyFromForm(f, extended = false) {
 const s = scheduleFromForm(f, extended);
 return { name: f.name.trim(), actionKind: f.actionKind, actionValue: f.actionValue, scheduleKind: s.kind, scheduleValue: s.value, enabled: !!f.enabled, notifyOnFailure: !!f.notifyOnFailure, notifyEmail: f.notifyOnFailure ? f.notifyEmail.trim() : null };
}

const STATUS = { success: ['Thành công', 'Succeeded'], failed: ['Lỗi', 'Failed'], running: ['Đang chạy', 'Running'], none: ['Chưa chạy', 'Not run yet'] };
export const statusLabel = (s, lang) => (STATUS[s || 'none'] || [s, s])[lang === 'vi' ? 0 : 1];
// Windows Task Scheduler / curl exit codes, in words a customer can act on.
export function exitMessage(code, lang) {
 if (code === 0 || code == null) return '';
 const known = { 22: ['Trang trả về lỗi HTTP (4xx/5xx).', 'The page returned an HTTP error (4xx/5xx).'], 28: ['Hết thời gian chờ 30 giây.', 'Timed out after 30 seconds.'], 7: ['Không kết nối được tới website.', 'Could not connect to the website.'], 267014: ['Tác vụ bị dừng vì chạy quá 30 phút.', 'The task was stopped after running over 30 minutes.'], 1: ['Tập lệnh kết thúc với lỗi.', 'The script ended with an error.'] };
 return (known[code] || [`Mã lỗi ${code}.`, `Exit code ${code}.`])[lang === 'vi' ? 0 : 1];
}
const SYNC = { none: ['Chưa đồng bộ', 'Not synced'], queued: ['Đang chờ Agent', 'Waiting for the Agent'], leased: ['Agent đang áp dụng', 'Agent is applying'], succeeded: ['Đã áp dụng lên máy chủ', 'Applied on the server'], needsAttention: ['Cần kiểm tra', 'Needs attention'], failed: ['Lỗi', 'Failed'] };
export const syncLabel = (s, lang) => (SYNC[s] || [s, s])[lang === 'vi' ? 0 : 1];
const ERRORS = {
 400: ['Dữ liệu chưa hợp lệ. Kiểm tra tên, đường dẫn, lịch và email.', 'Invalid data. Check the name, path, schedule and e-mail.'],
 403: ['Bạn không có quyền với website này.', 'You have no access to this website.'],
 404: ['Không tìm thấy tác vụ. Làm mới danh sách.', 'Task not found. Refresh the list.'],
 409: ['Không thực hiện được: trùng tên, đã đủ số tác vụ của gói, tác vụ đang tắt hoặc Agent đang bận. Thử lại sau ít phút.', 'Not possible: duplicate name, plan limit reached, task disabled or the Agent is busy. Try again shortly.']
};
export const taskError = (status, lang) => (ERRORS[status] || ['Không thực hiện được yêu cầu.', 'Could not complete the request.'])[lang === 'vi' ? 0 : 1];
