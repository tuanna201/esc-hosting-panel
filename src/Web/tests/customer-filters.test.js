import test from 'node:test';
import assert from 'node:assert/strict';
import { activeFilterCount, emptyCustomerFilters, filterCustomers } from '../src/customerFilters.js';

const rows = [
  { accountId: 'a', enabled: true, resellerNames: '', subscriptionNames: 'Basic', createdUtc: '2026-01-10T05:00:00Z' },
  { accountId: 'b', enabled: false, resellerNames: 'eschcm', subscriptionNames: '', createdUtc: '2026-02-01T00:00:00Z' },
  { accountId: 'c', enabled: true, resellerNames: 'eschn, eschcm', subscriptionNames: 'Pro', createdUtc: '2026-03-15T23:59:59Z' }
];
const ids = f => filterCustomers(rows, f).map(r => r.accountId);

test('no filters keeps every row', () => {
  assert.deepEqual(ids(emptyCustomerFilters()), ['a', 'b', 'c']);
  assert.deepEqual(ids(undefined), ['a', 'b', 'c']);
  assert.equal(activeFilterCount(emptyCustomerFilters()), 0);
});
test('status, provider and subscription filters', () => {
  assert.deepEqual(ids({ status: 'active' }), ['a', 'c']);
  assert.deepEqual(ids({ status: 'suspended' }), ['b']);
  assert.deepEqual(ids({ provider: 'admin' }), ['a']);
  assert.deepEqual(ids({ provider: ' ESCHN ' }), ['c']);
  assert.deepEqual(ids({ subscriptions: 'with' }), ['a', 'c']);
  assert.deepEqual(ids({ subscriptions: 'without' }), ['b']);
});
test('created range is inclusive of both days and ignores bad dates', () => {
  assert.deepEqual(ids({ createdFrom: '2026-02-01', createdTo: '2026-03-15' }), ['b', 'c']);
  assert.deepEqual(ids({ createdTo: '2026-01-10' }), ['a']);
  assert.deepEqual(ids({ createdFrom: 'not-a-date' }), ['a', 'b', 'c']);
  assert.equal(activeFilterCount({ status: 'active', provider: 'x' }), 2);
});
