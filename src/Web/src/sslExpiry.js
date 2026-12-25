// Customer-facing expiry warning for the website SSL tool. Pure; mirrors the 30/14/7/1 notice thresholds of the admin notices.
export function currentExpiry(orders) {
 const times = (orders || []).filter(o => o.state === 'issued' && o.notAfterUtc).map(o => Date.parse(o.notAfterUtc)).filter(Number.isFinite);
 return times.length ? Math.max(...times) : null;
}
export function expiryWarning(orders, now = Date.now()) {
 const at = currentExpiry(orders);
 if (at === null) return null;
 const left = at - now, day = 86400000;
 const level = left <= 0 ? 'expired' : left <= day ? 1 : left <= 7 * day ? 7 : left <= 14 * day ? 14 : left <= 30 * day ? 30 : null;
 return level === null ? null : { level, days: Math.max(0, Math.ceil(left / day)) };
}
export function expiryWarningText(w, lang) {
 if (!w) return '';
 if (w.level === 'expired') return lang === 'vi' ? 'Chứng chỉ đã hết hạn. Trình duyệt sẽ cảnh báo khách truy cập.' : 'The certificate has expired. Browsers will warn your visitors.';
 return lang === 'vi' ? `Chứng chỉ còn ${w.days} ngày là hết hạn.` : `The certificate expires in ${w.days} day(s).`;
}
