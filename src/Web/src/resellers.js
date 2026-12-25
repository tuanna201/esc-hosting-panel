// Pure reseller-page rules. No network, DOM or storage access.
export const PAGE_SIZES = [10, 25, 100, 'all'];
export const USERNAME_PATTERN = /^[a-z0-9._-]{3,64}$/;

export function filterResellers(rows, query) {
  const q = String(query ?? '').trim().toLocaleLowerCase();
  return (rows ?? []).filter(row => !q || String(row.username ?? '').toLocaleLowerCase().includes(q));
}

export function pageSlice(rows, page, size) {
  if (size === 'all') return { rows: [...rows], pages: 1, page: 1 };
  const length = Number(size) > 0 ? Number(size) : 10;
  const pages = Math.max(1, Math.ceil(rows.length / length));
  const current = Math.min(Math.max(1, Number(page) || 1), pages);
  return { rows: rows.slice((current - 1) * length, current * length), pages, page: current };
}

export function sortResellers(rows, key = 'username', descending = false) {
  const value = row => key === 'createdUtc' ? Date.parse(row.createdUtc) || 0
    : ['customerCount', 'subscriptionCount', 'websiteCount'].includes(key) ? Number(row[key]) || 0
    : String(row[key] ?? '').toLocaleLowerCase();
  const sorted = [...rows].sort((a, b) => {
    const left = value(a), right = value(b);
    return left < right ? -1 : left > right ? 1 : 0;
  });
  return descending ? sorted.reverse() : sorted;
}

// Passwords are generated in the browser only and never stored or logged.
export function generatePassword(length = 20, random = globalThis.crypto) {
  const sets = ['abcdefghijkmnopqrstuvwxyz', 'ABCDEFGHJKLMNPQRSTUVWXYZ', '23456789', '!@#$%^&*-_=+'];
  const all = sets.join('');
  // Rejection sampling avoids modulo bias.
  const below = bound => {
    const limit = Math.floor(0x100000000 / bound) * bound;
    const buffer = new Uint32Array(1);
    do random.getRandomValues(buffer); while (buffer[0] >= limit);
    return buffer[0] % bound;
  };
  const pick = chars => chars[below(chars.length)];
  const out = sets.map(pick);
  while (out.length < Math.max(length, 12)) out.push(pick(all));
  for (let i = out.length - 1; i > 0; i--) {
    const j = below(i + 1);
    [out[i], out[j]] = [out[j], out[i]];
  }
  return out.join('');
}

// Returns field -> message key; an empty object means the draft may be submitted.
export function validateReseller({ username, password, confirm }) {
  const errors = {};
  if (!USERNAME_PATTERN.test(String(username ?? ''))) errors.username = 'username';
  const secret = String(password ?? '');
  if (secret.length < 12 || secret.length > 1024) errors.password = 'password';
  else if (secret !== confirm) errors.confirm = 'confirm';
  return errors;
}

export const FIELD_ERRORS = {
  username: ['Tên người dùng gồm 3–64 ký tự a-z, 0-9, dấu chấm, gạch dưới hoặc gạch ngang.', 'Username must be 3–64 characters: a-z, 0-9, dot, underscore or hyphen.'],
  password: ['Mật khẩu phải có từ 12 đến 1024 ký tự.', 'Password must be 12 to 1024 characters.'],
  confirm: ['Mật khẩu nhập lại không khớp.', 'Password confirmation does not match.']
};

// Reseller removal (docs/reseller-removal.md): POST /admin/resellers/{id}/removal queues a paced, audited removal. The API itself
// stays off unless ESC_PANEL_RESELLER_REMOVAL=1; GET /admin/resellers/{id}/removal reports `enabled`, so the confirm button follows
// the server, not this constant. Removing a plain customer has no API yet and stays locked (see customerActions.js).
export const resellerRemoveSupported = true;

// The person must type the reseller's username (and a fresh authenticator code while MFA is on) before the button works.
export function removalReady({ rows, scope, info, typed, code }) {
  if (scope !== 'reseller' || !Array.isArray(rows) || rows.length !== 1 || !info?.enabled || info.status?.state && !['cancelled', 'completed'].includes(info.status.state)) return false;
  if (String(typed ?? '') !== rows[0].username) return false;
  return !info.mfaRequired || /^\d{6}$/.test(String(code ?? '').trim());
}

export function removalProgress(status, vi) {
  if (!status) return '';
  const base = vi ? `${status.subscriptionsDone}/${status.subscriptionsTotal} thuê bao đã gỡ` : `${status.subscriptionsDone}/${status.subscriptionsTotal} subscriptions removed`;
  const waiting = status.subscriptionsWaitingData || status.dataPending
    ? (vi ? `, ${status.subscriptionsWaitingData || status.dataPending} chờ xóa dữ liệu (đang tắt)` : `, ${status.subscriptionsWaitingData || status.dataPending} waiting for data deletion (off)`) : '';
  const names = vi
    ? { queued: 'Đã xếp hàng', running: 'Đang xóa', completed: 'Đã hoàn tất', cancelled: 'Đã hủy', needsAttention: 'Cần xử lý' }
    : { queued: 'Queued', running: 'Removing', completed: 'Completed', cancelled: 'Cancelled', needsAttention: 'Needs attention' };
  return (names[status.state] ?? status.state) + ': ' + base + waiting;
}

export function removalError(status, code, vi) {
  if (status === 403 && code === 'mfa_required') return vi ? 'Mã xác thực không đúng hoặc đã được dùng. Đợi mã mới rồi thử lại.' : 'The code is wrong or already used. Wait for the next code and try again.';
  if (status === 403) return vi ? 'Bạn không có quyền.' : 'Not allowed.';
  if (status === 429) return vi ? 'Quá nhiều lần thử. Hãy đợi vài phút.' : 'Too many attempts. Wait a few minutes.';
  if (status === 404) return vi ? 'Không tìm thấy đại lý.' : 'Reseller not found.';
  if (status === 400) return vi ? 'Tên người dùng xác nhận không khớp.' : 'The confirmation username does not match.';
  if (status === 409) {
    if (code === 'reseller_removal_disabled') return vi ? 'Tính năng xóa đại lý đang tắt trên máy chủ.' : 'Reseller removal is switched off on the server.';
    if (code === 'reseller_removal_alreadyRemoving') return vi ? 'Đại lý này đang được xóa.' : 'This reseller is already being removed.';
    if (code === 'reseller_removal_conflict') return vi ? 'Có tác vụ đang chạy trên thuê bao của đại lý. Đợi xong rồi thử lại.' : 'A job is running on one of the reseller\'s subscriptions. Try again when it has finished.';
    return vi ? 'Không thể thực hiện lúc này.' : 'This cannot be done right now.';
  }
  return vi ? 'Không thực hiện được yêu cầu.' : 'The request failed.';
}

// Reseller plans exist (migration 054, /admin/reseller-plans). Move/convert still only accept the "custom" plan.
export const resellerPlanSupported = true;
// A reseller owns no subscriptions: every subscription belongs to a customer tenant.
export const resellerSubscriptionActionsSupported = false;

// Match the reseller's customer tenants with customer accounts from GET /admin/customers.
// A tenant without a customer account is listed but cannot be selected for account actions.
export function customerRowsFor(tenants, accounts) {
  return (tenants ?? []).map(tenant => ({ ...tenant, accounts: (accounts ?? []).filter(a => a.tenantId === tenant.tenantId) }));
}

export function filterByText(rows, query, fields) {
  const q = String(query ?? '').trim().toLocaleLowerCase();
  return (rows ?? []).filter(row => !q || fields.some(f => String(row[f] ?? '').toLocaleLowerCase().includes(q)));
}

// Account rows (the shape the shared status rules expect) for the chosen tenant rows.
export function accountsOf(rows) {
  return rows.flatMap(row => row.accounts.map(a => ({ accountId: a.accountId, enabled: a.enabled, username: a.username, customerName: a.customerName || row.displayName })));
}

// Owners offered by "Move to": the administrator or any other reseller.
export function moveOwners(resellers, currentId) {
  return (resellers ?? []).filter(r => r.accountId !== currentId && r.enabled);
}
