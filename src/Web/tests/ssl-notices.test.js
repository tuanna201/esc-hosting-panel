import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { expiryWarning, expiryWarningText, currentExpiry } from '../src/sslExpiry.js';
import { thresholdLabel } from '../src/SslNotices.js';

const now = Date.parse('2026-12-25T00:00:00Z'), day = 86400000;
const order = days => [{ state: 'issued', notAfterUtc: new Date(now + days * day).toISOString() }];
test('customer warning uses the same thresholds as the admin notices', () => {
 assert.equal(expiryWarning(order(60), now), null);
 assert.equal(expiryWarning(order(31), now), null);
 assert.deepEqual(expiryWarning(order(30), now), { level: 30, days: 30 });
 assert.equal(expiryWarning(order(10), now).level, 14);
 assert.equal(expiryWarning(order(5), now).level, 7);
 assert.equal(expiryWarning(order(0.5), now).level, 1);
 assert.equal(expiryWarning(order(-1), now).level, 'expired');
 assert.equal(expiryWarning([], now), null);
 assert.equal(expiryWarning([{ state: 'failed', notAfterUtc: order(1)[0].notAfterUtc }], now), null);
});
test('newest issued certificate decides, so a renewal clears the warning', () => {
 const both = [...order(3), ...order(80)];
 assert.equal(currentExpiry(both), now + 80 * day);
 assert.equal(expiryWarning(both, now), null);
});
test('texts are bilingual and labels total', () => {
 assert.match(expiryWarningText({ level: 7, days: 5 }, 'vi'), /5 ngày/);
 assert.match(expiryWarningText({ level: 'expired', days: 0 }, 'en'), /expired/);
 assert.equal(expiryWarningText(null, 'en'), '');
 for (const d of [0, 1, 7, 14, 30]) assert.ok(thresholdLabel(d, 'vi') && thresholdLabel(d, 'en'));
});
test('alert center shows the SSL notices section for admins only and the customer panel shows the warning', () => {
 const src = readFileSync(new URL('../src/main.js', import.meta.url), 'utf8');
 assert.match(src, /<SslNotices v-if="page==='alerts' && principal\?\.role==='Admin'/);
 assert.match(src, /data-role="ssl-expiry-warning"/);
});
