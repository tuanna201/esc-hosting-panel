import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { filterRows, needsAttention, statusLabel, daysText, STATUS_ORDER } from '../src/SslOverviewPage.js';

const items = [
 { siteId: 'a', hostname: 'a.example.test', customerName: 'Alpha', tenantId: 't-a', serverId: 's1', status: 'expired', daysLeft: -2 },
 { siteId: 'b', hostname: 'b.example.test', customerName: 'Beta', tenantId: 't-b', serverId: 's1', status: 'valid', daysLeft: 70 },
 { siteId: 'c', hostname: 'c.example.test', customerName: 'Gamma', tenantId: 't-c', serverId: 's2', status: 'none', daysLeft: null }
];
test('attention filter keeps only certificates that need a person', () => {
 assert.deepEqual(filterRows(items, 'attention', '').map(r => r.siteId), ['a']);
 assert.deepEqual(filterRows(items, 'none', '').map(r => r.siteId), ['c']);
 assert.equal(filterRows(items, '', '').length, 3);
});
test('search matches domain, customer, tenant and server', () => {
 assert.deepEqual(filterRows(items, '', 'BETA').map(r => r.siteId), ['b']);
 assert.deepEqual(filterRows(items, '', 's2').map(r => r.siteId), ['c']);
 assert.deepEqual(filterRows(null, '', 'x'), []);
});
test('labels and days are bilingual and total', () => {
 for (const s of STATUS_ORDER) assert.ok(statusLabel(s, 'vi') && statusLabel(s, 'en'));
 assert.equal(statusLabel('unknown', 'en'), 'unknown');
 assert.equal(daysText(items[0], 'en'), 'expired');
 assert.equal(daysText(items[1], 'vi'), '70 ngày');
 assert.equal(daysText(items[2], 'en'), '—');
 assert.ok(needsAttention('critical') && !needsAttention('pending'));
});
test('overview page is wired into the admin menu and only for admins', () => {
 const src = readFileSync(new URL('../src/main.js', import.meta.url), 'utf8');
 assert.match(src, /id:'sslOverview'[^}]*admin:true/);
 assert.match(src, /<SslOverviewPage v-if="page==='sslOverview' && principal\?\.role==='Admin'"/);
});
test('customer SSL panel shows expiry and an HTTPS redirect control that only talks to the tenant-scoped endpoint', () => {
 const src = readFileSync(new URL('../src/main.js', import.meta.url), 'utf8');
 assert.match(src, /data-role="https-redirect"/);
 assert.match(src, /'\/api\/v1\/tenants\/'\+encodeURIComponent\(tenant\.value\)\+'\/websites\/'\+encodeURIComponent\(siteId\)\+'\/https-redirect'/);
 assert.match(src, /data-role="ssl-expiry"/);
});
test('overview page shows which Let\'s Encrypt environment is active', async () => {
 const src = readFileSync(new URL('../src/SslOverviewPage.js', import.meta.url), 'utf8');
 assert.match(src, /data-role="acme-directory"/);
 assert.match(src, /data\.value\?\.acmeDirectory === 'production'/);
});
import { actionError, lastErrorText } from '../src/SslOverviewPage.js';
test('row actions: errors are explained in Vietnamese and English', () => {
 for (const code of [401, 403, 404, 409, 500]) assert.ok(actionError(code, 'vi') && actionError(code, 'en'));
 assert.match(actionError(409, 'vi'), /chờ xử lý/);
 assert.match(lastErrorText('acme-rate-limit-guard-weekly', 'vi'), /4 chứng chỉ/);
 assert.equal(lastErrorText('something-else', 'vi'), 'something-else');
});
test('overview rows can enable and disable automatic SSL through the per-site API', () => {
 const src = readFileSync(new URL('../src/SslOverviewPage.js', import.meta.url), 'utf8');
 assert.match(src, /data-action="ssl-enable"/);
 assert.match(src, /data-action="ssl-disable"/);
 assert.match(src, /\/websites\/' \+ encodeURIComponent\(r\.siteId\) \+ '\/ssl'/);
 assert.match(src, /method: 'PUT'/);
});
