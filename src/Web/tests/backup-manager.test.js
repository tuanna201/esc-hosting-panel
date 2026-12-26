import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {compile} from 'vue';
import BackupManager from '../src/BackupManager.js';
import {rowStatus,statusLabel,hasActiveWork,filterRows,restoreOptions,restoreBody,typedConfirmOk,keepCountError,siteScheduleBody,backupNowBody,backupNowError} from '../src/backupHelpers.js';

const now=Date.parse('2026-12-26T12:00:00Z');
const row={backupId:'b1',siteId:'s1',hostname:'a.example.vn',scope:'full',origin:'manual',state:'ready',retentionUntilUtc:'2027-01-05T00:00:00Z',busy:false,hasFiles:true,hasDatabases:true};

test('row status: ready, busy, expiring, queued and unknown states',()=>{
 assert.equal(rowStatus(row,now),'ready');
 assert.equal(rowStatus({...row,busy:true},now),'busy');
 assert.equal(rowStatus({...row,retentionUntilUtc:'2026-12-26T11:00:00Z'},now),'expiring');
 assert.equal(rowStatus({...row,state:'queued'},now),'queued');
 assert.equal(rowStatus({...row,state:'running'},now),'running');
 assert.equal(rowStatus({...row,state:'needsAttention'},now),'needsAttention');
 assert.equal(rowStatus({...row,state:'weird'},now),'failed');
 assert.equal(rowStatus(null,now),'failed');
 assert.equal(statusLabel('expiring','vi'),'Chờ xóa');
 assert.equal(statusLabel('nope','en'),'Failed');
});
test('the list refreshes itself only while something is moving',()=>{
 assert.equal(hasActiveWork([row]),false);
 assert.equal(hasActiveWork([row,{...row,state:'running'}]),true);
 assert.equal(hasActiveWork([{...row,busy:true}]),true);
 assert.equal(hasActiveWork(null),false);
});
test('filters by website, type and status',()=>{
 const rows=[row,{...row,backupId:'b2',siteId:'s2',origin:'scheduled'},{...row,backupId:'b3',state:'queued'}];
 assert.equal(filterRows(rows,{},now).length,3);
 assert.deepEqual(filterRows(rows,{siteId:'s2'},now).map(r=>r.backupId),['b2']);
 assert.deepEqual(filterRows(rows,{origin:'scheduled'},now).map(r=>r.backupId),['b2']);
 assert.deepEqual(filterRows(rows,{status:'queued'},now).map(r=>r.backupId),['b3']);
});
test('restoring one component needs the switch and a backup that has both components',()=>{
 const on=restoreOptions(row,true), off=restoreOptions(row,false);
 assert.deepEqual(on.map(o=>[o.value,o.enabled]),[['all',true],['files',true],['databases',true]]);
 assert.deepEqual(off.map(o=>[o.value,o.enabled]),[['all',true],['files',false],['databases',false]]);
 assert.equal(restoreOptions({...row,hasDatabases:false},true)[1].enabled,false);
 assert.equal(restoreOptions({...row,hasFiles:false,hasDatabases:false},true)[0].enabled,false);
 assert.equal(restoreOptions(null,true)[0].enabled,false);
});
test('restore body: confirmation always, components only when one is chosen, safety copy follows the switch',()=>{
 assert.deepEqual(restoreBody('all',true),{confirm:true,safetySnapshot:true});
 assert.deepEqual(restoreBody('files',true),{confirm:true,safetySnapshot:true,components:'files'});
 assert.deepEqual(restoreBody('databases',false),{confirm:true,safetySnapshot:false,components:'databases'});
 assert.equal('components' in restoreBody('mail',true),false);
});
test('destructive dialogs need the box and the website name typed back',()=>{
 assert.equal(typedConfirmOk('A.Example.vn ','a.example.vn',true),true);
 assert.equal(typedConfirmOk('a.example.vn','a.example.vn',false),false);
 assert.equal(typedConfirmOk('other.vn','a.example.vn',true),false);
 assert.equal(typedConfirmOk('','',true),false);
});
test('keep count and schedule body',()=>{
 for(const ok of ['',null,undefined,1,60,'7'])assert.equal(keepCountError(ok),'',String(ok));
 for(const bad of [0,61,1.5,'x',-1])assert.equal(keepCountError(bad),'keep',String(bad));
 const form={scope:'full',cadence:'daily',dayOfWeek:1,timeUtc:'02:00',retentionDays:7,enabled:true,keepCount:5};
 assert.equal(siteScheduleBody(form,true).keepCount,5);
 assert.equal('keepCount' in siteScheduleBody(form,false),false);
 assert.equal('keepCount' in siteScheduleBody({...form,keepCount:''},true),false);
});
test('back up now form',()=>{
 const f={target:'website',siteId:'s1',subscriptionId:'',scope:'full',retentionDays:7};
 assert.equal(backupNowError(f),'');
 assert.equal(backupNowError({...f,siteId:''}),'target');
 assert.equal(backupNowError({...f,target:'subscription'}),'target');
 assert.equal(backupNowError({...f,target:'subscription',subscriptionId:'x'}),'');
 assert.equal(backupNowError({...f,scope:'mail'}),'scope');
 assert.equal(backupNowError({...f,retentionDays:0}),'retention');
 assert.equal(backupNowError({...f,retentionDays:91}),'retention');
 assert.deepEqual(backupNowBody(f),{scope:'full',retentionDays:7});
});
test('component compiles, has the Plesk toolbar, three confirmation dialogs and no secrets',()=>{
 assert.equal(typeof compile(BackupManager.template),'function');
 const t=BackupManager.template;
 for(const marker of ['data-action="backup-now"','data-dialog="backup"','data-dialog="restore"','data-dialog="delete"','data-action="confirm-restore"','data-action="confirm-delete"','data-role="backup-list"','data-role="schedule-form"','data-role="keep-count"'])assert.ok(t.includes(marker),marker);
 // restore and delete buttons stay disabled until the typed name and the box match
 assert.match(t,/data-action="confirm-restore" :disabled="busy\|\|!confirmOk"/);
 assert.match(t,/data-action="confirm-delete" :disabled="busy\|\|!confirmOk"/);
 assert.match(t,/v-if="canDelete\(r\)"/);
 assert.doesNotMatch(t,/password|secret|accessKey|storageKey/i);
});
test('the backup page uses the new manager and no longer carries the old per-website form',()=>{
 const main=readFileSync(new URL('../src/main.js',import.meta.url),'utf8');
 assert.match(main,/<BackupManager v-if="tenant/);
 assert.match(main,/<BackupAdmin v-if/);
 assert.doesNotMatch(main,/backupRequest|restoreBackup|deleteBackup|backupExportRequest/);
 // no custom path or key ever leaves the browser
 const src=readFileSync(new URL('../src/BackupManager.js',import.meta.url),'utf8');
 assert.doesNotMatch(src,/storageKey|documentRoot|physicalPath/);
});
