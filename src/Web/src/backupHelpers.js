// Pure helpers for the backup pages (unit tested, no network). Actions stay on the server: the API refuses
// anything these helpers merely hide, so a stale or tampered UI cannot delete or restore what it should not.
const BUSY = new Set(['queued', 'leased', 'needsAttention']);

export const ORIGIN_LABELS = {
  manual: ['Thủ công', 'Manual'],
  scheduled: ['Theo lịch', 'Scheduled'],
  'pre-restore': ['Bản an toàn trước khôi phục', 'Pre-restore safety copy']
};
export function originLabel(origin, lang) { const e = ORIGIN_LABELS[origin] || ORIGIN_LABELS.manual; return e[lang === 'vi' ? 0 : 1]; }

export function formatBytes(value) {
  const n = Number(value);
  if (value === null || value === undefined || !Number.isFinite(n) || n < 0) return '—';
  if (n < 1024) return n + ' B';
  const units = ['KB', 'MB', 'GB', 'TB']; let v = n / 1024, i = 0;
  while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  return v.toFixed(v >= 100 ? 0 : 1) + ' ' + units[i];
}

// A ready, unexpired backup with no operation in flight can be deleted (the server re-checks all of it).
export function canDelete(backup, manage, now = Date.now()) {
  return !!manage && backup?.state === 'ready' && Date.parse(backup.retentionUntilUtc) > now && !BUSY.has(backup.lastOperationState);
}
// Delete only moves the retention date to now; until the Agent's cleanup runs the row is "waiting for removal".
export function isExpiring(backup, now = Date.now()) {
  return backup?.state === 'ready' && Date.parse(backup.retentionUntilUtc) <= now;
}
export function canRestore(backup, now = Date.now()) {
  return backup?.state === 'ready' && Date.parse(backup.retentionUntilUtc) > now && !BUSY.has(backup.lastOperationState);
}

export const OUTCOME_LABELS = {
  queued: ['Đã xếp hàng', 'Queued'],
  conflict: ['Bỏ qua: đang có tác vụ hoặc hết hạn mức', 'Skipped: busy or over quota'],
  notReady: ['Bỏ qua: website chưa sẵn sàng', 'Skipped: website not ready'],
  subscriptionUnavailable: ['Bỏ qua: thuê bao không khả dụng', 'Skipped: subscription unavailable'],
  forbidden: ['Không đủ quyền', 'Not allowed']
};
export function outcomeLabel(status, lang) { const e = OUTCOME_LABELS[status] || [String(status), String(status)]; return e[lang === 'vi' ? 0 : 1]; }

export const ERROR_TEXT = {
  delete_confirmation_required: ['Cần xác nhận trước khi xóa bản sao lưu.', 'Confirm before deleting the backup.']
};

// Share of websites that have a ready, unexpired backup from the last 7 days (null when there are no websites).
export function coveragePercent(overview) {
  const total = Number(overview?.websites);
  if (!Number.isFinite(total) || total <= 0) return null;
  return Math.min(100, Math.round(100 * Number(overview.websitesWithRecentReady || 0) / total));
}

export function scheduleError(form) {
  if (!['full', 'files', 'databases'].includes(form.scope)) return 'scope';
  if (!['daily', 'weekly'].includes(form.cadence)) return 'cadence';
  if (form.cadence === 'weekly' && !(Number.isInteger(Number(form.dayOfWeek)) && form.dayOfWeek >= 0 && form.dayOfWeek <= 6)) return 'day';
  if (!/^([01]\d|2[0-3]):[0-5]\d$/.test(String(form.timeUtc || ''))) return 'time';
  const days = Number(form.retentionDays);
  if (!Number.isInteger(days) || days < 1 || days > 90) return 'retention';
  return '';
}
export function scheduleBody(form) {
  return { scope: form.scope, cadence: form.cadence, dayOfWeek: form.cadence === 'weekly' ? Number(form.dayOfWeek) : null, timeUtc: form.timeUtc, retentionDays: Number(form.retentionDays), enabled: !!form.enabled };
}

// ---- Plesk-style Backup Manager (BackupManager.js) -------------------------------------------------------------
// Status shown in the single list. The server still decides what is allowed; this only labels and hides buttons.
export const STATUS_LABELS = {
  ready: ['Hoàn tất', 'Ready'],
  queued: ['Đang chờ', 'Queued'],
  running: ['Đang chạy', 'Running'],
  busy: ['Đang có tác vụ', 'Operation in progress'],
  needsAttention: ['Cần xử lý', 'Needs attention'],
  failed: ['Lỗi', 'Failed'],
  expiring: ['Chờ xóa', 'Pending removal'],
  deleting: ['Đang xóa', 'Deleting']
};
export function rowStatus(row, now = Date.now()) {
  if (!row) return 'failed';
  if (row.state === 'ready') {
    if (Date.parse(row.retentionUntilUtc) <= now) return 'expiring';
    return row.busy ? 'busy' : 'ready';
  }
  return STATUS_LABELS[row.state] ? row.state : 'failed';
}
export function statusLabel(status, lang) { const e = STATUS_LABELS[status] || STATUS_LABELS.failed; return e[lang === 'vi' ? 0 : 1]; }
// Rows that are still moving: the list refreshes itself while any of these exist.
export function hasActiveWork(rows) { return (rows || []).some(r => r.busy || r.state === 'queued' || r.state === 'running' || r.state === 'deleting'); }

export function filterRows(rows, { siteId = '', origin = '', status = '' } = {}, now = Date.now()) {
  return (rows || []).filter(r => (!siteId || r.siteId === siteId) && (!origin || r.origin === origin) && (!status || rowStatus(r, now) === status));
}

// Restore choices. "Everything" works with the existing engine; choosing only files or only databases needs the
// backup-management switch and that component to exist in the backup. Mail and IIS configuration are not part of
// ESC backups, so they are never offered (the dialog says so).
export function restoreOptions(row, manage) {
  const options = [{ value: 'all', enabled: !!row && (row.hasFiles || row.hasDatabases) }];
  options.push({ value: 'files', enabled: !!manage && !!row?.hasFiles && !!row?.hasDatabases });
  options.push({ value: 'databases', enabled: !!manage && !!row?.hasFiles && !!row?.hasDatabases });
  return options;
}
export function restoreBody(choice, manage) {
  const body = { confirm: true, safetySnapshot: !!manage };
  if (choice === 'files' || choice === 'databases') body.components = choice;
  return body;
}
// The destructive dialogs need both a ticked box and the website name typed back.
export function typedConfirmOk(typed, hostname, ticked) {
  return !!ticked && !!hostname && String(typed || '').trim().toLowerCase() === String(hostname).trim().toLowerCase();
}
export function keepCountError(value) {
  if (value === '' || value === null || value === undefined) return '';
  const n = Number(value);
  return Number.isInteger(n) && n >= 1 && n <= 60 ? '' : 'keep';
}
export function siteScheduleBody(form, manage) {
  const body = scheduleBody(form);
  if (manage && form.keepCount !== '' && form.keepCount !== null && form.keepCount !== undefined) body.keepCount = Number(form.keepCount);
  return body;
}
export function backupNowBody(form) {
  const days = Number(form.retentionDays);
  return { scope: form.scope, retentionDays: days };
}
export function backupNowError(form) {
  if (!['full', 'files', 'databases'].includes(form.scope)) return 'scope';
  const days = Number(form.retentionDays);
  if (!Number.isInteger(days) || days < 1 || days > 90) return 'retention';
  if (form.target === 'subscription' ? !form.subscriptionId : !form.siteId) return 'target';
  return '';
}
