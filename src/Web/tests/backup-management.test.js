import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {compile} from 'vue';
import BackupAdmin from '../src/BackupAdmin.js';
import {canDelete,canRestore,isExpiring,originLabel,formatBytes,outcomeLabel,coveragePercent,scheduleError,scheduleBody} from '../src/backupHelpers.js';

const now=Date.parse('2026-12-25T12:00:00Z');
const ready={state:'ready',retentionUntilUtc:'2027-01-01T00:00:00Z',lastOperationState:'succeeded'};

test('delete is offered only for an idle, unexpired ready backup and only when the feature is on',()=>{
 assert.equal(canDelete(ready,true,now),true);
 assert.equal(canDelete(ready,false,now),false);
 for(const busy of ['queued','leased','needsAttention'])assert.equal(canDelete({...ready,lastOperationState:busy},true,now),false,busy);
 for(const state of ['queued','running','needsAttention','deleting','deleted'])assert.equal(canDelete({...ready,state},true,now),false,state);
 assert.equal(canDelete({...ready,retentionUntilUtc:'2026-12-25T11:59:59Z'},true,now),false);
 assert.equal(canDelete(null,true,now),false);
});
test('restore needs a ready, unexpired, idle backup; an expiring one is shown as pending removal',()=>{
 assert.equal(canRestore(ready,now),true);
 assert.equal(canRestore({...ready,lastOperationState:'queued'},now),false);
 const expiring={...ready,retentionUntilUtc:'2026-12-25T12:00:00Z'};
 assert.equal(canRestore(expiring,now),false);
 assert.equal(isExpiring(expiring,now),true);
 assert.equal(isExpiring(ready,now),false);
 assert.equal(isExpiring({...expiring,state:'deleted'},now),false);
});
test('labels and sizes',()=>{
 assert.equal(originLabel('pre-restore','en'),'Pre-restore safety copy');
 assert.equal(originLabel('scheduled','vi'),'Theo lịch');
 assert.equal(originLabel('anything-else','en'),'Manual');
 assert.equal(formatBytes(null),'—');assert.equal(formatBytes(-1),'—');assert.equal(formatBytes('x'),'—');
 assert.equal(formatBytes(0),'0 B');assert.equal(formatBytes(1048576),'1.0 MB');assert.equal(formatBytes(5*1024**3),'5.0 GB');assert.equal(formatBytes(150*1024**2),'150 MB');
 assert.match(outcomeLabel('conflict','en'),/busy or over quota/);
 assert.equal(outcomeLabel('mystery','en'),'mystery');
});
test('coverage never exceeds 100% and handles empty fleets',()=>{
 assert.equal(coveragePercent({websites:4,websitesWithRecentReady:3}),75);
 assert.equal(coveragePercent({websites:2,websitesWithRecentReady:9}),100);
 assert.equal(coveragePercent({websites:0,websitesWithRecentReady:0}),null);
 assert.equal(coveragePercent(null),null);
});
test('default schedule form is validated like the server and sends a clean body',()=>{
 const ok={scope:'full',cadence:'weekly',dayOfWeek:3,timeUtc:'02:30',retentionDays:7,enabled:true};
 assert.equal(scheduleError(ok),'');
 assert.equal(scheduleError({...ok,scope:'all'}),'scope');
 assert.equal(scheduleError({...ok,cadence:'hourly'}),'cadence');
 assert.equal(scheduleError({...ok,dayOfWeek:7}),'day');
 assert.equal(scheduleError({...ok,cadence:'daily',dayOfWeek:null}),'');
 assert.equal(scheduleError({...ok,timeUtc:'24:00'}),'time');
 assert.equal(scheduleError({...ok,timeUtc:'2:30'}),'time');
 assert.equal(scheduleError({...ok,retentionDays:0}),'retention');
 assert.equal(scheduleError({...ok,retentionDays:91}),'retention');
 assert.equal(scheduleError({...ok,retentionDays:1.5}),'retention');
 assert.deepEqual(scheduleBody(ok),{scope:'full',cadence:'weekly',dayOfWeek:3,timeUtc:'02:30',retentionDays:7,enabled:true});
 assert.equal(scheduleBody({...ok,cadence:'daily'}).dayOfWeek,null);
});
test('admin backup component compiles, is read-only without the feature flag and shows no secrets',()=>{
 assert.equal(typeof compile(BackupAdmin.template),'function');
 assert.match(BackupAdmin.template,/data-role="manage-off"/);
 assert.match(BackupAdmin.template,/:disabled="busy\|\|!manage\|\|!!invalid\|\|!confirmed"/);
 assert.doesNotMatch(BackupAdmin.template,/password|secret|accessKey/i);
});
test('backup page wires delete and subscription backup behind the feature flag',()=>{
 const main=readFileSync(new URL('../src/main.js',import.meta.url),'utf8');
 assert.match(main,/canDelete\(b,backupManage\)/);
 assert.match(main,/v-if="backupManage" data-role="subscription-backup"/);
 assert.match(main,/'\/api\/v1\/backup\/features'/);
 assert.match(main,/\/delete',\{method:'POST'/);
 // restore never sends a safety opt-out: the server default (snapshot first) always applies.
 assert.doesNotMatch(main,/safetySnapshot/);
});
