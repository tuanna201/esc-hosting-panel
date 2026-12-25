import test from 'node:test';
import assert from 'node:assert/strict';
import {compile} from 'vue';
import ResellerPlans,{draftOf,bodyOf,invalidLimit,limitFields} from '../src/ResellerPlans.js';
import ResellersPage from '../src/ResellersPage.js';

const plan={planId:'p1',planCode:'r100',displayName:'R100',enabled:true,resellerCount:2,overusePolicy:'notify',
 limits:{maxCustomers:5,maxSubscriptions:null,maxWebsites:10,maxDomains:null,maxDatabases:null,maxTransferAccounts:null,diskQuotaMb:2048,bandwidthQuotaMbMonth:null},
 permissions:{createWebsites:true,manageDomains:false,manageDatabases:true,manageFtp:true}};

function setup(calls,responder){
 globalThis.fetch=async(url,init={})=>{
  calls.push({url,method:init.method||'GET',body:init.body?JSON.parse(init.body):undefined});
  const data=responder(url,init);
  return {ok:true,status:data===null?204:200,json:async()=>data};
 };
 return ResellerPlans.setup({token:'x',lang:'vi'},{});
}
const tick=()=>new Promise(r=>setTimeout(r,0));

test('template compiles; no tenant field; mail limit is explained, not faked',()=>{
 assert.equal(typeof compile(ResellerPlans.template),'function');
 assert.ok(!/tenant/i.test(ResellerPlans.template));
 assert.ok(ResellerPlans.template.includes('Tài khoản thư'));
 assert.deepEqual(limitFields.map(f=>f[0]),['maxCustomers','maxSubscriptions','maxWebsites','maxDomains','maxDatabases','maxTransferAccounts','diskQuotaMb','bandwidthQuotaMbMonth']);
});
test('draft keeps unlimited as null, copy drops identity, body is what the API takes',()=>{
 const d=draftOf(plan);
 assert.equal(d.limits.maxSubscriptions,null);
 assert.equal(d.limits.maxCustomers,5);
 assert.equal(d.permissions.manageDomains,false);
 const c=draftOf(plan,true);
 assert.equal(c.planCode,'');assert.equal(c.displayName,'');assert.equal(c.enabled,true);assert.equal(c.limits.maxCustomers,5);
 const body=bodyOf({...d,planCode:' r1 ',displayName:' X '});
 assert.equal(body.planCode,'r1');assert.equal(body.displayName,'X');assert.equal(body.limits.diskQuotaMb,2048);assert.equal(body.overusePolicy,'notify');
 assert.equal(invalidLimit(d),undefined);
 d.limits.maxWebsites=0;assert.equal(invalidLimit(d)[0],'maxWebsites');
 d.limits.maxWebsites=NaN;assert.equal(invalidLimit(d)[0],'maxWebsites');
 d.limits.maxWebsites=null;assert.equal(invalidLimit(d),undefined);
});
test('lists plans, creates one with unlimited limits, and reloads',async()=>{
 const calls=[];
 const ui=setup(calls,(url,init)=>init.method==='POST'?{planId:'n'}:[plan]);
 await ui.load();
 assert.equal(ui.rows.value.length,1);
 assert.equal(ui.limitText(null),'Không giới hạn');
 assert.equal(ui.limitText(2048,true),'2 GB');
 ui.open();
 ui.draft.value.planCode='new1';ui.draft.value.displayName='New';
 ui.setUnlimited('maxWebsites',false);assert.equal(ui.draft.value.limits.maxWebsites,20);
 ui.setUnlimited('maxWebsites',true);assert.equal(ui.draft.value.limits.maxWebsites,null);
 assert.equal(await ui.save(),true);
 const post=calls.find(c=>c.method==='POST');
 assert.equal(post.url,'/api/v1/admin/reseller-plans');
 assert.equal(post.body.limits.maxWebsites,null);assert.equal(post.body.overusePolicy,'block');
 assert.equal(ui.draft.value,null);
});
test('edit sends PUT with the plan id; an invalid limit stays on the resources tab and sends nothing',async()=>{
 const calls=[];
 const ui=setup(calls,()=>[plan]);
 await ui.load();
 ui.open(plan);
 ui.tab.value=2;ui.draft.value.limits.maxCustomers=-3;
 assert.equal(await ui.save(),false);assert.equal(ui.tab.value,0);
 assert.ok(!calls.some(c=>c.method==='PUT'));
 ui.draft.value.limits.maxCustomers=7;
 assert.equal(await ui.save(),true);
 assert.equal(calls.find(c=>c.method==='PUT').url,'/api/v1/admin/reseller-plans/p1');
});
test('copy needs exactly one plan; remove needs plans no reseller uses and a second click',async()=>{
 const calls=[];
 const unused={...plan,planId:'p2',planCode:'r2',resellerCount:0};
 const ui=setup(calls,(url,init)=>init.method==='DELETE'?null:[plan,unused]);
 await ui.load();
 assert.equal(ui.canCopy.value,false);
 ui.selected.value=['p1'];assert.equal(ui.canCopy.value,true);assert.equal(ui.canRemove.value,false);
 ui.copySelected();assert.equal(ui.draft.value.planCode,'');assert.equal(ui.original.value,null);
 ui.draft.value=null;
 ui.selected.value=['p2'];assert.equal(ui.canRemove.value,true);
 await tick();
 assert.equal(await ui.remove(),false);
 assert.ok(!calls.some(c=>c.method==='DELETE'));
 assert.equal(await ui.remove(),true);
 assert.equal(calls.find(c=>c.method==='DELETE').url,'/api/v1/admin/reseller-plans/p2');
});

test('change reseller plan: dry run first, overuse needs a confirmation, then the plan is sent with confirmOveruse',async()=>{
 const calls=[];
 globalThis.fetch=async(url,init={})=>{
  const body=init.body?JSON.parse(init.body):undefined;
  calls.push({url,method:init.method||'GET',body});
  let data=[];
  if(url.endsWith('/plan'))data=body.dryRun?{outcome:'wouldChange',fromPlan:'A',toPlan:'B',overuse:[{resource:'websites',used:12,limit:10}]}:{outcome:'changed',overuse:[]};
  return {ok:true,status:200,json:async()=>data};
 };
 const ui=ResellersPage.setup({token:'x',lang:'vi',principal:{role:'Admin'}},{emit(){}});
 await tick();
 ui.dialog.value={kind:'plan',reseller:{accountId:'a1'}};
 ui.planChoice.value='p1';
 await ui.previewPlan();
 assert.equal(calls.at(-1).body.dryRun,true);
 assert.equal(ui.overuseNeedsConfirm.value,true);
 assert.equal(await ui.confirmPlan(),false);
 assert.ok(!calls.some(c=>c.url.endsWith('/plan')&&!c.body.dryRun));
 ui.planConfirm.value=true;
 assert.equal(await ui.confirmPlan(),true);
 const sent=calls.filter(c=>c.url.endsWith('/plan')).at(-1);
 assert.deepEqual(sent.body,{planId:'p1',confirmOveruse:true});
});
test('reseller detail shows used / limit lines with unlimited and overuse flags',()=>{
 const html=ResellersPage.template;
 assert.match(html,/data-panel="plan-limits"/);
 assert.match(html,/data-role="plan-preview"/);
 assert.match(html,/data-field="confirm-overuse"/);
 assert.ok(!/tenant-field|name="tenant"/i.test(html));
});
