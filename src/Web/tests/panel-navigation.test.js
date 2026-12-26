import test from 'node:test';
import assert from 'node:assert/strict';
import {chooseServer,visiblePages,percentUsed,pageReads,helpText} from '../src/panelNavigation.js';
test('choose only enabled sole server, preserve explicit selection/auto',()=>{
 const a={serverId:'a',enabled:true}, b={serverId:'b',enabled:true}, disabled={serverId:'c',enabled:false};
 assert.equal(chooseServer([a,disabled],''),'a');
 assert.equal(chooseServer([a,b],''),'');
 assert.equal(chooseServer([a,b],'b'),'b');
 assert.equal(chooseServer([a],'auto'),'auto');
 assert.equal(chooseServer([disabled],'c'),'');
});
test('navigation excludes admin and sign-in-only modules',()=>{
 const groups=[{items:[{id:'home'},{id:'servers',admin:true},{id:'account'}]}];
 assert.deepEqual(visiblePages(groups,{role:'Customer'},false).map(x=>x.id),['home','account']);
 assert.deepEqual(visiblePages(groups,{role:'Admin'},true).map(x=>x.id),['account']);
 assert.deepEqual(visiblePages(groups,null,false).map(x=>x.id),['account']);
});
test('auto-entry is read-only and scope-aware',()=>{
 assert.deepEqual(pageReads('websites','Customer',true,false),['catalog','jobs']);
 assert.deepEqual(pageReads('backup','Customer',false,false),[]);
 assert.deepEqual(pageReads('servers','Customer',true,false),[]);
 assert.deepEqual(pageReads('servers','Admin',false,false),['servers']);
 assert.deepEqual(pageReads('websites','Admin',true,true),[]);
 assert.deepEqual(pageReads('recovery','Admin',true,false),[]);
});
test('unknown or invalid resource samples stay unknown',()=>{
 assert.equal(percentUsed(2,8),75);assert.equal(percentUsed(0,0),null);
 assert.equal(percentUsed(null,8),null);assert.equal(percentUsed(9,8),null);
 assert.equal(percentUsed(8,8),0);
});
test('help available in both languages',()=>{assert.match(helpText('backup','en'),/checksums/);assert.match(helpText('backup','vi'),/checksum/);});
import {sidebarGroups,hostingCountRequests} from '../src/panelNavigation.js';
import {readFileSync} from 'node:fs';
function mainGroups(){
 const src=readFileSync(new URL('../src/main.js',import.meta.url),'utf8');
 const body=src.slice(src.indexOf('const navGroups=['),src.indexOf('function navigate(id)'));
 return new Function(body.replace('const navGroups=','return ').replace(/;\s*(const navCounts[\s\S]*)?$/,''))();
}
test('hosting sidebar group lists exactly the five Plesk items in order',()=>{
 const groups=sidebarGroups(mainGroups());
 const hosting=groups.find(g=>g.en==='Hosting services');
 assert.equal(hosting.vi,'Dịch vụ lưu trữ');
 assert.deepEqual(hosting.items.map(i=>i.id),['accounts','resellers','domainList','subscriptions','plans']);
 assert.deepEqual(hosting.items.map(i=>i.vi),['Khách hàng','Đại lý','Tên miền','Thuê bao','Gói dịch vụ']);
});
test('removed items leave the sidebar but stay routable',()=>{
 const all=mainGroups();
 const shown=sidebarGroups(all).flatMap(g=>g.items).map(i=>i.id);
 const routable=visiblePages(all,{role:'Customer'},false).map(i=>i.id);
 for(const id of ['websites','files','transfer','redirects','scheduled','databases','github']){
  assert.ok(!shown.includes(id),id+' hidden from sidebar');
  assert.ok(routable.includes(id),id+' still navigable');
 }
 assert.ok(visiblePages(all,{role:'Admin'},false).some(i=>i.id==='tenants'));
});
test('admin-only hosting items stay hidden from customers',()=>{
 const ids=visiblePages(sidebarGroups(mainGroups()),{role:'Customer'},false).map(i=>i.id);
 assert.ok(ids.includes('subscriptions'));
 for(const id of ['accounts','resellers','domainList','plans'])assert.ok(!ids.includes(id));
});
test('count badges read cheap list endpoints',()=>{
 const reqs=Object.fromEntries(hostingCountRequests().map(r=>[r.id,r]));
 assert.equal(reqs.accounts.count([1,2,3]),3);
 assert.equal(reqs.domainList.count({total:64,items:[{}]}),64);
 assert.equal(reqs.subscriptions.count({total:34,items:[]}),34);
 assert.ok(Number.isNaN(reqs.plans.count({error:1})));
 assert.match(reqs.domainList.url,/size=1/);
});
test('Tenant menu entry is gone from the sidebar but the page stays routable for admins',()=>{
 const all=mainGroups();
 const shown=sidebarGroups(all).flatMap(g=>g.items);
 assert.ok(!shown.some(i=>i.id==='tenants'),'tenants hidden from sidebar');
 assert.ok(!shown.some(i=>/tenant/i.test(i.vi)||/tenant/i.test(i.en)),'no sidebar label says Tenant');
 assert.ok(visiblePages(all,{role:'Admin'},false).some(i=>i.id==='tenants'));
 assert.ok(!visiblePages(all,{role:'Customer'},false).some(i=>i.id==='tenants'));
});
test('customer menu is a flat Plesk-style group; admins keep their own menu',()=>{
 const all=mainGroups(),customer={role:'Customer'},admin={role:'Admin'};
 const shown=sidebarGroups(all,customer);
 const mine=shown.find(g=>g.en==='My services');
 assert.deepEqual(mine.items.map(i=>i.id),['websites','files','databases','transfer','backup','scheduled','stats']);
 assert.ok(!shown.some(g=>g.en==='Server management'),'customers see no server group');
 assert.deepEqual(shown.map(g=>g.en),['Overview','Hosting services','My services','Personal']);
 const adminShown=sidebarGroups(all,admin);
 assert.ok(!adminShown.some(g=>g.en==='My services'));
 assert.ok(adminShown.find(g=>g.en==='Server management').items.some(i=>i.id==='backup'));
 assert.ok(!sidebarGroups(all,null).some(g=>g.en==='My services'));
});
test('customer routes stay reachable and unique, admin pages stay blocked',()=>{
 const all=mainGroups();
 const ids=visiblePages(all,{role:'Customer'},false).map(i=>i.id);
 assert.equal(new Set(ids).size,ids.length);
 for(const id of ['stats','backup','files','databases','transfer','scheduled','websites','redirects','github'])assert.ok(ids.includes(id),id);
 for(const id of ['tools','servers','audit','accounts'])assert.ok(!ids.includes(id),id);
 assert.deepEqual(pageReads('stats','Customer',true,false),['catalog']);
});

test('SSL/TLS is a tenant page with a help text',async()=>{
 const m=await import('../src/panelNavigation.js');
 assert.ok(m.needsTenantList('ssl',false));
 assert.deepEqual(m.pageReads('ssl','Customer',true,false),['catalog']);
 assert.ok(m.helpText('ssl','vi').includes('SSL'));
});

test('Hosting & PHP settings is a tenant page with a help text',async()=>{
 const m=await import('../src/panelNavigation.js');
 assert.ok(m.needsTenantList('hosting',false));
 assert.ok(m.helpText('hosting','en').includes('Document Root'));
});
