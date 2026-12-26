import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { actionableIds, filterAccounts, pageAccounts, sortAccounts } from '../src/accountList.js';
const rows = [
 { accountId: 'a', username: 'admin', role: 'Admin', enabled: true, createdUtc: '2026-01-01T00:00:00Z' },
 { accountId: 'b', username: 'quochung', contactName: 'Quốc Hùng', email: 'hung@example.vn', role: 'Customer', enabled: true, createdUtc: '2026-03-01T00:00:00Z' },
 { accountId: 'c', username: 'qa-reset', role: 'Customer', enabled: false, createdUtc: '2026-02-01T00:00:00Z' },
 { accountId: 'd', username: 'eschn', role: 'Reseller', enabled: true, createdUtc: '2026-04-01T00:00:00Z' }
];
test('search, role and status filters combine', () => {
 assert.deepEqual(filterAccounts(rows, { query: 'Q' }).map(r => r.accountId), ['b', 'c']);
 assert.deepEqual(filterAccounts(rows, { role: 'Customer', status: 'disabled' }).map(r => r.accountId), ['c']);
 assert.deepEqual(filterAccounts(rows, { query: 'hung@example' }).map(r => r.accountId), ['b']);
 assert.deepEqual(filterAccounts(rows, { query: 'quốc' }).map(r => r.accountId), ['b']);
 assert.equal(filterAccounts(rows, {}).length, 4);
});
test('sorting is stable by username and can be reversed', () => {
 assert.deepEqual(sortAccounts(rows).map(r => r.username), ['admin', 'eschn', 'qa-reset', 'quochung']);
 assert.deepEqual(sortAccounts(rows, 'created', true).map(r => r.accountId), ['d', 'b', 'c', 'a']);
 assert.deepEqual(sortAccounts(rows, 'role').map(r => r.role), ['Admin', 'Customer', 'Customer', 'Reseller']);
});
test('paging clamps the page and 0 means all', () => {
 assert.equal(pageAccounts(rows, 9, 3).page, 2);
 assert.equal(pageAccounts(rows, 2, 3).rows.length, 1);
 assert.equal(pageAccounts(rows, 1, 0).rows.length, 4);
});
test('the signed-in admin is never actionable', () => {
 assert.deepEqual(actionableIds(rows, 'a'), ['b', 'c', 'd']);
});
test('the account list reuses the existing guarded actions and is wired into the page', () => {
 const src = readFileSync(new URL('../src/main.js', import.meta.url), 'utf8');
 assert.match(src, /<AccountsTable /);
 assert.match(src, /return changeRole\(account\)/);
 const table = readFileSync(new URL('../src/AccountsTable.js', import.meta.url), 'utf8');
 assert.match(table, /selectable\.has\(a\.accountId\)/);
});
