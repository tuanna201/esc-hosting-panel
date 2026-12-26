import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import DatabaseUsers, { accessLabel, canChange, databaseUserError, databasesFor, enginesOf, grantsPayload, needsPolling, selectionOf, userStatusLabel, validLabel } from '../src/DatabaseUsers.js';
import DatabasesPage from '../src/DatabasesPage.js';

const dbs = [
 { databaseId: 'a', engine: 'mariadb', databaseName: 'escd_a', state: 'ready' },
 { databaseId: 'b', engine: 'mariadb', databaseName: 'escd_b', state: 'queued' },
 { databaseId: 'c', engine: 'sqlserver', databaseName: 'escd_c', state: 'ready' },
 { databaseId: 'd', engine: 'mysql', databaseName: 'escd_d', state: 'needsAttention' }
];
test('only ready databases can be granted, grouped by engine', () => {
 assert.deepEqual(enginesOf(dbs), ['mariadb', 'sqlserver']);
 assert.deepEqual(databasesFor(dbs, 'mariadb').map(d => d.databaseId), ['a']);
 assert.deepEqual(databasesFor(dbs, 'mysql'), []);
 assert.deepEqual(enginesOf(null), []);
});
test('the request body keeps only valid access levels', () => {
 assert.deepEqual(grantsPayload({ a: 'full', b: 'read', c: 'owner', d: '' }), [{ databaseId: 'a', access: 'full' }, { databaseId: 'b', access: 'read' }]);
 assert.deepEqual(grantsPayload(null), []);
 assert.deepEqual(selectionOf({ grants: [{ databaseId: 'a', access: 'read' }] }), { a: 'read' });
});
test('user names follow the server rule', () => {
 for (const ok of ['abc', 'app_web', 'A-b_c9']) assert.ok(validLabel(ok), ok);
 for (const bad of ['', 'ab', '1abc', 'a b', 'a.b', "a'b", 'x'.repeat(33)]) assert.ok(!validLabel(bad), bad);
});
test('a running task wins in the status column and keeps the list refreshing', () => {
 assert.equal(userStatusLabel({ state: 'ready' }, 'vi'), 'Hoạt động');
 assert.equal(userStatusLabel({ state: 'ready', pendingOperation: 'password' }, 'en'), 'Changing password');
 assert.equal(userStatusLabel({ state: 'needsAttention' }, 'en'), 'Needs attention');
 assert.ok(needsPolling([{ state: 'ready' }, { state: 'provisioning' }]));
 assert.ok(needsPolling([{ state: 'ready', pendingOperation: 'sync' }]));
 assert.ok(!needsPolling([{ state: 'ready' }, { state: 'needsAttention' }]));
 assert.ok(canChange({ state: 'ready' }) && canChange({ state: 'needsAttention' }));
 assert.ok(!canChange({ state: 'ready', pendingOperation: 'sync' }) && !canChange({ state: 'removing' }) && !canChange(null));
 assert.equal(accessLabel('read', 'en'), 'Read only');
});
test('errors are explained in both languages and never leak details', () => {
 for (const status of [0, 400, 403, 404, 409, 501]) for (const lang of ['vi', 'en']) assert.ok(databaseUserError(status, lang).length > 10);
 assert.match(databaseUserError(501, 'vi'), /chưa được bật/);
});
test('the page never asks for a password and shows it only through the one-time reveal', () => {
 const template = DatabaseUsers.template;
 assert.ok(!/type="password"/i.test(template) && !/v-model="password"/.test(template));
 assert.match(template, /credential\/reveal|reveal\(u\)/);
 const source = readFileSync(new URL('../src/DatabaseUsers.js', import.meta.url), 'utf8');
 assert.ok(!/localStorage|sessionStorage|console\.log/.test(source));
});
test('the databases page opens the user tab only when a domain is chosen and has no tenant field', () => {
 const template = DatabasesPage.template;
 assert.match(template, /Quản lý người dùng/);
 assert.match(template, /<DatabaseUsers[^>]*:site-id="siteId"/);
 assert.ok(!/tenant/i.test(readFileSync(new URL('../src/DatabasesPage.js', import.meta.url), 'utf8')));
});
