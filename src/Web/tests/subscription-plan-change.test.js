import test from 'node:test';
import assert from 'node:assert/strict';
import {compile} from 'vue';
import Page,{outcomeLabel,violationLabel} from '../src/SubscriptionsPage.js';

const rows=[{subscriptionId:'s1',displayName:'a.vn',planCode:'old',status:'active'},{subscriptionId:'s2',displayName:'b.vn',planCode:'old',status:'active'}];
const plans=[{planId:'p1',planCode:'new',displayName:'New',enabled:true,maxWebsites:5,diskQuotaMb:100,bandwidthQuotaMbMonth:200,maxDatabasesPerSite:1,maxBackupSetsPerSite:2}];
function setup(calls,{admin=true,change}={}){
 globalThis.fetch=async(url,init={})=>{
  calls.push({url,init});
  const json=async()=>url.includes('service-plans')?plans:url.includes('change-plan')?change(JSON.parse(init.body)):url.includes('/admin/tenants')?[{tenantId:'t1',displayName:'T1'}]:{items:rows,total:2};
  return {ok:true,status:200,json};
 };
 const ui=Page.setup({token:'x',lang:'en',tenant:'',principal:{role:admin?'Admin':'Customer',tenants:[]}},{emit(){}});
 ui.rows.value=rows;
 return ui;
}
test('template compiles and has no leftover disabled plan button',()=>{
 assert.equal(typeof compile(Page.template),'function');
 assert.ok(!Page.template.includes('Chưa có API đổi gói'));
});
test('plan/owner buttons need a selection',()=>{
 const ui=setup([]);
 assert.equal(ui.hasSelection.value,false);
 ui.selected.value=['s1','s2'];
 assert.equal(ui.hasSelection.value,true);
 assert.equal(setup([],{admin:false}).hasSelection.value,false);
});
test('dry-run first, then apply; per-subscription results, rejection kept',async()=>{
 const calls=[];
 const ui=setup(calls,{change:b=>({dryRun:b.dryRun,results:[
  {subscriptionId:'s1',outcome:b.dryRun?'wouldChange':'changed',fromPlanCode:'old',toPlanCode:'new',violations:[]},
  {subscriptionId:'s2',outcome:'belowUsage',fromPlanCode:'old',toPlanCode:'new',violations:[{resource:'diskMb',used:300,limit:100}]}]})});
 ui.selected.value=['s1','s2'];
 await ui.openPlanDialog();
 assert.equal(ui.planChoice.value,'');
 await ui.reviewPlan();            // no plan chosen: nothing sent
 assert.ok(!calls.some(c=>c.url.includes('change-plan')));
 ui.planChoice.value='p1';
 await ui.reviewPlan();
 assert.equal(ui.planStep.value,'confirm');
 assert.equal(JSON.parse(calls.at(-1).init.body).dryRun,true);
 assert.equal(ui.applicable.value,1);
 assert.match(ui.violationText({resource:'diskMb',used:300,limit:100}),/300 > 100/);
 await ui.applyPlan();
 assert.equal(JSON.parse(calls.filter(c=>c.url.includes('change-plan')).at(-1).init.body).dryRun,false);
 assert.equal(ui.planStep.value,'result');
 assert.equal(ui.planResults.value[1].outcome,'belowUsage');
});
test('owner dialog is informational and cannot apply',async()=>{
 const calls=[];const ui=setup(calls);ui.selected.value=['s1'];
 await ui.openOwnerDialog();
 assert.equal(ui.ownerOptions.value.length,1);
 ui.ownerSearch.value='zzz';assert.equal(ui.ownerOptions.value.length,0);
 assert.ok(Page.template.includes('data-role="owner-note"'));
 assert.ok(!calls.some(c=>c.init.method&&c.init.method!=='GET'));
});
test('labels cover every outcome',()=>{
 for(const k of ['wouldChange','changed','unchanged','belowUsage','planUnavailable','notFound','conflict'])assert.ok(outcomeLabel[k],k);
 assert.ok(violationLabel.diskMb);
});

test('bulk status: confirmation first, per-subscription results, list icons update',async()=>{
 const calls=[];
 const ui=setup(calls);
 const base=globalThis.fetch;
 globalThis.fetch=async(url,init={})=>{
  if(url.includes('/s2/status')){calls.push({url,init});return {ok:false,status:409,json:async()=>null};}
  return base(url,init);
 };
 ui.rows.value=[...rows,{subscriptionId:'s3',displayName:'c.vn',status:'suspended'},{subscriptionId:'s4',displayName:'d.vn',status:'cancelled'}].map(r=>({...r}));
 ui.selected.value=['s1','s2','s3','s4'];
 ui.chooseStatus('suspended');
 assert.equal(ui.dialog.value.next,'suspended');
 assert.ok(!calls.some(c=>c.init.method==='PUT'),'nothing is sent before confirmation');
 await ui.changeStatus();
 const put=calls.filter(c=>c.init.method==='PUT');
 assert.deepEqual(put.map(c=>c.url.split('/').at(-2)),['s1','s2']);
 const by=Object.fromEntries(ui.statusResults.value.map(r=>[r.subscriptionId,r.outcome]));
 assert.deepEqual(by,{s1:'changed',s2:'failed',s3:'unchanged',s4:'skipped'});
});
test('status menu needs selection and admin',()=>{
 const ui=setup([]);ui.chooseStatus('suspended');assert.equal(ui.dialog.value,null);
 assert.ok(Page.template.includes('data-status="suspended"')&&Page.template.includes('data-status="active"'));
});

test('remove dialog: needs checkbox, posts one confirmed request, shows per-subscription results',async()=>{
 const calls=[];const ui=setup(calls,{change:()=>({})});
 const base=globalThis.fetch;
 globalThis.fetch=async(url,init={})=>{
  if(url.includes('/websites'))return {ok:true,status:200,json:async()=>[{subscriptionId:'s1',hostname:'m.a.vn'},{subscriptionId:'s9',hostname:'x.vn'}]};
  if(url.includes('/subscriptions/remove')){calls.push({url,init});return {ok:true,status:200,json:async()=>({results:[{subscriptionId:'s1',outcome:'requested'},{subscriptionId:'s2',outcome:'conflict'}]})};}
  return base(url,init);
 };
 ui.rows.value=rows.map(r=>({...r,tenantId:'t1'}));ui.selected.value=['s1','s2'];
 await ui.openRemoveDialog();
 assert.deepEqual(ui.removeSites.value.s1,['m.a.vn']);
 assert.equal(ui.canRemove.value,false);
 await ui.removeSubscriptions();
 assert.ok(!calls.some(c=>c.url.includes('/subscriptions/remove')),'nothing sent without the checkbox');
 ui.removeConfirm.value=true;
 assert.equal(ui.canRemove.value,true);
 await ui.removeSubscriptions();
 const sent=calls.filter(c=>c.url.includes('/subscriptions/remove'));
 assert.equal(sent.length,1);
 assert.deepEqual(JSON.parse(sent[0].init.body),{subscriptionIds:['s1','s2'],confirm:true});
 assert.deepEqual(ui.removeResults.value.map(r=>r.outcome),['requested','conflict']);
 assert.equal(ui.canRemove.value,false,'cannot be submitted twice');
});
test('list shows the removal state',()=>{
 const ui=setup([]);
 assert.match(ui.removalText({removalState:'waitingData'}),/data deletion/);
 assert.ok(Page.template.includes('data-role="removing"'));
});
