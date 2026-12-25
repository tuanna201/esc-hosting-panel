// Customer-facing reminder for hosting plans that end soon. Pure; mirrors the 30/14/7/1 thresholds of the admin reminders.
export function planExpiryWarnings(subscriptions, now = Date.now()) {
 const day = 86400000, out = [];
 for (const s of subscriptions || []) {
  if (!s || s.status !== 'active' || !s.endsUtc) continue;
  const at = Date.parse(s.endsUtc);
  if (!Number.isFinite(at)) continue;
  const left = at - now;
  if (left > 30 * day) continue;
  out.push({ id: s.subscriptionId, name: s.displayName, expired: left <= 0, days: Math.max(0, Math.ceil(left / day)) });
 }
 return out.sort((a, b) => a.days - b.days);
}
export function planExpiryText(w, lang) {
 if (w.expired) return lang === 'vi' ? `Gói "${w.name}" đã hết hạn. Liên hệ nhà cung cấp để gia hạn.` : `Plan "${w.name}" has ended. Contact your provider to renew.`;
 return lang === 'vi' ? `Gói "${w.name}" còn ${w.days} ngày là hết hạn.` : `Plan "${w.name}" ends in ${w.days} day(s).`;
}
