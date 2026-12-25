import test from 'node:test';
import assert from 'node:assert/strict';
import {limitRows} from '../src/AccountUsage.js';
import {hubGroups} from '../src/ToolsHub.js';
import {readFileSync} from 'node:fs';
const usage={websiteCount:1,maxWebsites:3,diskBytes:5*1048576,diskQuotaMb:1024,bandwidthMonthBytes:0,bandwidthQuotaMbMonth:2048,measuredUtc:'2026-12-25T00:00:00Z',databaseCount:2,maxDatabasesPerSite:5,backupCount:1,maxBackupSetsPerSite:2};
test('account usage rows show used versus plan limit',()=>{
 const rows=Object.fromEntries(limitRows(usage,'vi').map(r=>[r.key,r]));
 assert.deepEqual([rows.websites.used,rows.websites.limit],[1,3]);
 assert.deepEqual([rows.disk.used,rows.disk.limit],[5,1024]);
 assert.equal(rows.databases.limit,15);
 assert.equal(rows.backups.limit,6);
});
test('older API answers without per-site limits still render the core rows',()=>{
 const rows=limitRows({...usage,maxDatabasesPerSite:undefined,maxBackupSetsPerSite:undefined},'en');
 assert.deepEqual(rows.map(r=>r.key),['websites','disk','traffic']);
});
test('unmeasured usage is flagged so the page shows a dash',()=>{
 assert.equal(limitRows({...usage,measuredUtc:null},'en').find(r=>r.key==='disk').measured,false);
});
test('tools hub groups mirror the Plesk server-management groups and only link to real pages',()=>{
 const groups=hubGroups();
 assert.deepEqual(groups.map(g=>g.id),['security','server','services','tasks','notifications','api','system']);
 const src=readFileSync(new URL('../src/main.js',import.meta.url),'utf8');
 for(const i of groups.flatMap(g=>g.items).filter(i=>i.id))assert.ok(src.includes("id:'"+i.id+"'"),i.id+' is a real page');
});
test('customer pages never take a tenant from anywhere but the picker/session',()=>{
 const src=readFileSync(new URL('../src/main.js',import.meta.url),'utf8');
 assert.match(src,/<StatsLogsPage :key="tenant" :tenant="tenant"/);
 assert.match(src,/<AccountUsage v-if="principal\.role!=='Admin'/);
});
