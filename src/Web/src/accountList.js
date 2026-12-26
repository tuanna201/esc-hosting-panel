// Pure helpers for the Plesk-style account table (search, filter, sort, paging). No network, DOM or storage access.
export const PAGE_SIZES = [10, 25, 100, 0];

export function filterAccounts(rows, { query = '', role = '', status = '' } = {}) {
  const q = String(query).trim().toLocaleLowerCase();
  return (rows ?? []).filter(a => {
    if (role && a.role !== role) return false;
    if (status === 'active' && !a.enabled) return false;
    if (status === 'disabled' && a.enabled) return false;
    return !q || [a.username, a.contactName, a.email].some(v => String(v ?? '').toLocaleLowerCase().includes(q));
  });
}

const keys = {
  username: a => String(a.username ?? '').toLocaleLowerCase(),
  name: a => String(a.contactName ?? '').toLocaleLowerCase(),
  email: a => String(a.email ?? '').toLocaleLowerCase(),
  role: a => String(a.role ?? ''),
  status: a => (a.enabled ? 0 : 1),
  created: a => Date.parse(a.createdUtc) || 0
};

export function sortAccounts(rows, column = 'username', desc = false) {
  const key = keys[column] ?? keys.username;
  const sign = desc ? -1 : 1;
  return [...(rows ?? [])].sort((x, y) => {
    const a = key(x), b = key(y);
    return (a < b ? -1 : a > b ? 1 : 0) * sign || keys.username(x).localeCompare(keys.username(y));
  });
}

// size 0 = all rows. The page number is clamped, so a shrinking list never leaves an empty page.
export function pageAccounts(rows, page = 1, size = 25) {
  const list = rows ?? [];
  if (!size) return { rows: list, pages: 1, page: 1 };
  const pages = Math.max(1, Math.ceil(list.length / size));
  const p = Math.min(Math.max(1, page | 0), pages);
  return { rows: list.slice((p - 1) * size, p * size), pages, page: p };
}

// Accounts the signed-in admin may act on: never their own.
export const actionableIds = (rows, selfId) => (rows ?? []).filter(a => a.accountId !== selfId).map(a => a.accountId);
