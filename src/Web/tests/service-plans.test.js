import test from 'node:test';
import assert from 'node:assert/strict';
import {compile} from 'vue';
import ServicePlans,{draftOf} from '../src/ServicePlans.js';

const plan={...draftOf(),planId:'a',displayName:'B100',planCode:'b100',allowPhp:false,maxDatabasesPerSite:0,activeSubscriptions:3};
const setup=(request,plans=[plan])=>ServicePlans.setup({lang:'vi',plans,request},{emit(){}});

test('plan editor compiles and copies limits without inheriting identity',async()=>{
 assert.equal(typeof compile(ServicePlans.template),'function');
 let saved;
 const ui=setup(async(data,id)=>{saved={data,id};return true});
 ui.open(plan,true);
 const d=ui.draft.value;
 assert.equal(d.planCode,'');
 assert.equal(d.allowPhp,false);
 assert.equal(d.maxDatabasesPerSite,0);
 assert.ok(!('planId' in d));
 d.planCode='b200';
 await ui.save();
 assert.equal(saved.id,undefined);
 assert.equal(saved.data.planCode,'b200');
 assert.equal(plan.planCode,'b100');
 assert.equal(ui.draft.value,null);
});
test('active subscriptions block disabling and invalid RAM selects performance',async()=>{
 let calls=0;
 const ui=setup(async(_,id)=>{assert.equal(id,'a');calls++;return false});
 ui.open(plan);
 ui.draft.value.enabled=false;
 await ui.save();
 ui.draft.value.enabled=true;
 ui.draft.value.privateMemoryMb=45;
 await ui.save();
 assert.equal(ui.tab.value,2);
 assert.equal(calls,0);
 ui.draft.value.privateMemoryMb=128;
 await ui.save();
 assert.equal(calls,1);
 assert.ok(ui.draft.value);
});
test('filter by status and search by code across pages',()=>{
 const ui=setup(null,Array.from({length:11},(_,i)=>({...plan,planCode:'sku'+i,enabled:i<10})));
 assert.equal(ui.pages.value,2);
 ui.status.value='off';
 ui.search.value='SKU10';
 assert.equal(ui.rows.value.length,1);
 assert.equal(ui.rows.value[0].planCode,'sku10');
});
test('three Plesk tabs render; the reseller tab hosts the reseller plans page; add-ons stay disabled and read-only',()=>{
 const ui=setup(null);
 assert.equal(ui.mainTab.value,'hosting');
 ui.pick('reseller');assert.equal(ui.mainTab.value,'reseller');
 ui.pick('addons');assert.equal(ui.mainTab.value,'addons');
 const tpl=ServicePlans.template;
 for(const label of ['Gói dịch vụ lưu trữ','Gói dịch vụ đại lý','Các dịch vụ bổ sung','Thêm phần bổ sung','Làm cho có hiệu lực','Gỡ bỏ dịch vụ','Nhà cung cấp','Số lượng thuê bao'])assert.ok(tpl.includes(label),label);
 assert.ok(tpl.includes('<ResellerPlans :token="token" :lang="lang"/>'));
 assert.ok(!tpl.includes('Máy chủ chưa hỗ trợ gói dịch vụ đại lý'));
 // add-on toolbar has no click handlers, so nothing can call the API
 const addons=tpl.slice(tpl.indexOf("<template v-else>\n   <p>{{t('Dịch vụ bổ sung"));
 assert.ok(!/@click=/.test(addons.replace(/<\/template>\s*<\/template>\s*<form[\s\S]*/,'')));
 assert.ok(!tpl.includes('tenant'));
});
test('copy plans needs exactly one selected plan and opens an identity-free draft',()=>{
 const plans=[plan,{...plan,planId:'b',planCode:'b200'}];
 const ui=setup(null,plans);
 assert.equal(ui.canCopy.value,false);
 ui.chooseAll(true);
 assert.equal(ui.selected.value.length,2);
 assert.equal(ui.allChosen.value,true);
 ui.copySelected();assert.equal(ui.draft.value,null);
 ui.chooseAll(false);ui.selected.value=['b'];
 ui.copySelected();
 assert.equal(ui.draft.value.planCode,'');
 assert.equal(ui.original.value,null);
});
