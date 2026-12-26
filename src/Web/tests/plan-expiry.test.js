import test from 'node:test';
import assert from 'node:assert/strict';
import { planExpiryWarnings, planExpiryText } from '../src/planExpiry.js';

const now = Date.parse('2026-12-25T00:00:00Z'), day = 86400000;
const sub = (id, status, d) => ({ subscriptionId: id, displayName: id, status, endsUtc: d === null ? null : new Date(now + d * day).toISOString() });

test('only active plans ending within 30 days (or already ended) warn, soonest first', () => {
 const w = planExpiryWarnings([sub('far', 'active', 90), sub('soon', 'active', 5), sub('ended', 'active', -2), sub('open', 'active', null), sub('susp', 'suspended', 3), sub('edge', 'active', 30)], now);
 assert.deepEqual(w.map(x => x.id), ['ended', 'soon', 'edge']);
 assert.equal(w[0].expired, true);
 assert.equal(w[1].days, 5);
});
test('texts are bilingual and name the plan', () => {
 const [ended, soon] = planExpiryWarnings([sub('A', 'active', -1), sub('B', 'active', 3)], now);
 assert.match(planExpiryText(ended, 'vi'), /hết hạn/); assert.match(planExpiryText(ended, 'en'), /has ended/);
 assert.match(planExpiryText(soon, 'vi'), /còn 3 ngày/); assert.match(planExpiryText(soon, 'en'), /3 day/);
});
test('bad data does not throw', () => {
 assert.deepEqual(planExpiryWarnings(null, now), []);
 assert.deepEqual(planExpiryWarnings([{ status: 'active', endsUtc: 'nope' }, null], now), []);
});
