// Pure client-side advanced filters for the admin customer list (Plesk "Advanced filters"). No network, DOM or storage access.
export const emptyCustomerFilters = () => ({ status: '', provider: '', subscriptions: '', createdFrom: '', createdTo: '' });

const day = value => /^\d{4}-\d{2}-\d{2}$/.test(String(value ?? '')) ? Date.parse(value + 'T00:00:00Z') : NaN;

export function activeFilterCount(filters) {
  return Object.values(filters ?? {}).filter(Boolean).length;
}

// provider: '' = any, 'admin' = no reseller, otherwise a case-insensitive substring of the reseller names.
// subscriptions: '' = any, 'with' = has at least one, 'without' = none.
// createdFrom/createdTo are inclusive YYYY-MM-DD days (UTC).
export function filterCustomers(rows, filters) {
  const f = { ...emptyCustomerFilters(), ...(filters ?? {}) };
  const provider = String(f.provider).trim().toLocaleLowerCase();
  const from = day(f.createdFrom), to = day(f.createdTo);
  return (rows ?? []).filter(row => {
    if (f.status === 'active' && !row.enabled) return false;
    if (f.status === 'suspended' && row.enabled) return false;
    const names = String(row.resellerNames ?? '').trim();
    if (provider === 'admin' ? names : provider && !names.toLocaleLowerCase().includes(provider)) return false;
    const hasSubs = String(row.subscriptionNames ?? '').trim() !== '';
    if (f.subscriptions === 'with' && !hasSubs) return false;
    if (f.subscriptions === 'without' && hasSubs) return false;
    if (!Number.isNaN(from) || !Number.isNaN(to)) {
      const created = Date.parse(row.createdUtc);
      if (Number.isNaN(created)) return false;
      if (!Number.isNaN(from) && created < from) return false;
      if (!Number.isNaN(to) && created >= to + 86400000) return false;
    }
    return true;
  });
}
