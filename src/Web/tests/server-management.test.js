import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {uptimeLabel,serviceRows,availableActions,confirmationValid,diskRows,memoryPercent,filterAudit,SERVER_VIEWS,serviceStateLabel} from '../src/serverManagementHelpers.js';
import {visiblePages} from '../src/panelNavigation.js';
const catalog=[{name:'W3SVC',display:'IIS',start:true,stop:false,restart:true},{name:'FTPSVC',display:'FTP',start:true,stop:true,restart:true},{name:'WAS',display:'WAS',start:false,stop:false,restart:false}];
test('uptime label handles days, hours and invalid values',()=>{
 assert.equal(uptimeLabel(93784,'vi'),'1 ngày 2 giờ');assert.equal(uptimeLabel(3700,'en'),'1 h 1 min');assert.equal(uptimeLabel(-1,'vi'),'—');assert.equal(uptimeLabel(null,'vi'),'—');
});
test('service rows come only from the allow-list; catalog state overrides legacy state',()=>{
 const rows=serviceRows({services:[{name:'W3SVC',state:'stopped'},{name:'EVIL',state:'running'}],serviceCatalog:[{name:'W3SVC',state:'running'},{name:'FTPSVC',state:'stopped'},{name:'Other',state:'running'}]},catalog);
 assert.deepEqual(rows.map(r=>[r.name,r.state]),[['W3SVC','running'],['FTPSVC','stopped']]);
});
test('actions are offered only when control is on, data is fresh and the allow-list permits',()=>{
 const iis={name:'W3SVC',state:'running',start:true,stop:false,restart:true};
 assert.deepEqual(availableActions(iis,true,true),['restart']);
 assert.deepEqual(availableActions(iis,false,true),[]);
 assert.deepEqual(availableActions(iis,true,false),[]);
 assert.deepEqual(availableActions({...iis,state:'stopped'},true,true),['start']);
 assert.deepEqual(availableActions({name:'FTPSVC',state:'running',start:true,stop:true,restart:true},true,true),['restart','stop']);
 assert.deepEqual(availableActions({name:'WAS',state:'running',start:false,stop:false,restart:false},true,true),[]);
 assert.deepEqual(availableActions({...iis,state:'notInstalled'},true,true),[]);
});
test('typed confirmation must equal the service name exactly',()=>{
 assert.equal(confirmationValid('FTPSVC','FTPSVC'),true);assert.equal(confirmationValid('FTPSVC','ftpsvc'),false);assert.equal(confirmationValid('FTPSVC',''),false);assert.equal(confirmationValid('',''),false);
});
test('disk and memory helpers reject impossible values',()=>{
 assert.deepEqual(diskRows({host:{disks:[{name:'C:',totalBytes:100,availableBytes:25},{name:'D:',totalBytes:10,availableBytes:20}]}}).map(d=>d.usedPercent),[75]);
 assert.equal(memoryPercent({host:{memory:{totalBytes:8,availableBytes:2}}}),75);assert.equal(memoryPercent({host:{memory:{totalBytes:0,availableBytes:0}}}),null);
});
test('audit filtering by prefix and outcome; unknown state label is safe',()=>{
 const ev=[{action:'server.service.restart.W3SVC',outcome:'success'},{action:'login',outcome:'failure'}];
 assert.equal(filterAudit(ev,'server.','').length,1);assert.equal(filterAudit(ev,'','failure').length,1);assert.equal(serviceStateLabel('weird','en'),'Unknown');
});
test('server pages are admin-only in navigation and registered in the app',()=>{
 const src=readFileSync(new URL('../src/main.js',import.meta.url),'utf8');
 const groups=[{items:SERVER_VIEWS.map(id=>({id,admin:true}))}];
 assert.deepEqual(visiblePages(groups,{role:'Customer'},false),[]);assert.equal(visiblePages(groups,{role:'Admin'},false).length,5);
 for(const id of SERVER_VIEWS)assert.ok(src.includes("id:'"+id+"'"),id+' is a nav item');
 assert.match(src,/<ServerManagement v-if="SERVER_VIEWS\.includes\(page\) && principal\?\.role==='Admin' && !signInOnly"/);
 assert.ok(!/tenant/i.test(readFileSync(new URL('../src/ServerManagement.js',import.meta.url),'utf8').replace(/tenants/gi,'')) ,'no tenant field on server pages');
});
