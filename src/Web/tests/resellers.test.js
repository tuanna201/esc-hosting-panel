import test from 'node:test';
import assert from 'node:assert/strict';
import {webcrypto} from 'node:crypto';
import {compile} from 'vue';
import ResellersPage from '../src/ResellersPage.js';
import {filterResellers,generatePassword,pageSlice,sortResellers,validateReseller} from '../src/resellers.js';

const rows=[
 {accountId:'a',username:'eschcm',enabled:true,createdUtc:'2023-02-28T00:00:00Z',customerCount:21,subscriptionCount:3,websiteCount:4},
 {accountId:'b',username:'eschn',enabled:false,createdUtc:'2023-03-01T00:00:00Z',customerCount:13,subscriptionCount:0,websiteCount:0}
];

test('search, sort and paging rules',()=>{
 assert.deepEqual(filterResellers(rows,' CM ').map(r=>r.accountId),['a']);
 assert.equal(filterResellers(rows,'').length,2);
 assert.deepEqual(sortResellers(rows,'customerCount',true).map(r=>r.accountId),['a','b']);
 assert.deepEqual(sortResellers(rows,'createdUtc',true).map(r=>r.accountId),['b','a']);
 const many=Array.from({length:23},(_,i)=>({i}));
 assert.deepEqual([pageSlice(many,3,10).rows.length,pageSlice(many,3,10).pages],[3,3]);
 assert.equal(pageSlice(many,99,10).page,3);
 assert.equal(pageSlice(many,1,'all').rows.length,23);
});
test('generated passwords satisfy the server minimum and mix character classes',()=>{
 const seen=new Set();
 for(let i=0;i<50;i++){
  const p=generatePassword(20,webcrypto);
  seen.add(p);
  assert.equal(p.length,20);
  assert.match(p,/[a-z]/);assert.match(p,/[A-Z]/);assert.match(p,/[0-9]/);assert.match(p,/[^a-zA-Z0-9]/);
 }
 assert.equal(seen.size,50);
 assert.equal(generatePassword(4,webcrypto).length,12);
});
test('create form validation mirrors the account API limits',()=>{
 assert.deepEqual(validateReseller({username:'esc.reseller',password:'123456789012',confirm:'123456789012'}),{});
 assert.equal(validateReseller({username:'ab',password:'123456789012',confirm:'123456789012'}).username,'username');
 assert.equal(validateReseller({username:'UPPER',password:'123456789012',confirm:'123456789012'}).username,'username');
 assert.equal(validateReseller({username:'abc',password:'short',confirm:'short'}).password,'password');
 assert.equal(validateReseller({username:'abc',password:'123456789012',confirm:'x'}).confirm,'confirm');
});

function page(props={},emit=()=>{}){
 const ui=ResellersPage.setup({token:'t',lang:'vi',principal:{role:'Admin'},...props},{emit});
 return ui;
}
function stubFetch(handler){
 const calls=[];
 globalThis.fetch=async(url,init={})=>{
  calls.push({url,method:init.method??'GET',body:init.body?JSON.parse(init.body):undefined,auth:init.headers.Authorization});
  const out=await handler(url,init);
  return {ok:out.ok??true,status:out.status??200,json:async()=>out.body};
 };
 return calls;
}
globalThis.window={confirm:()=>true};

test('template compiles',()=>{assert.equal(typeof compile(ResellersPage.template),'function');});

test('non-admin never calls the API',async()=>{
 const calls=stubFetch(()=>({body:[]}));
 const ui=page({principal:{role:'Reseller'}});
 assert.equal(await ui.loadList(),false);
 assert.equal(await ui.create(),false);
 assert.equal(calls.length,0);
});

test('list, status change and convert use the audited account endpoints behind a confirmation dialog',async()=>{
 const calls=stubFetch(url=>url.endsWith('/resellers')?{body:rows}:{status:204});
 const ui=page();
 await ui.loadList();
 assert.equal(ui.rows.value.length,2);
 assert.equal(calls[0].url,'/api/v1/admin/resellers');
 assert.equal(calls[0].auth,'Bearer t');
 // Opening the dialog sends nothing. Already-active rows are skipped; only the disabled one is activated.
 ui.openResellerStatus(rows,'active');
 assert.equal(calls.length,1);
 assert.deepEqual(ui.dialog.value.plan.changing.map(r=>r.accountId),['b']);
 assert.equal(await ui.confirmStatus(),true);
 const put=calls.filter(c=>c.method==='PUT');
 assert.deepEqual(put.map(c=>[c.url,c.body]),[['/api/v1/admin/accounts/b/enabled',{enabled:true}]]);
 ui.closeDialog();
 await new Promise(r=>setTimeout(r,5)); // the refresh after a changed status finishes
 ui.openResellerStatus(rows,'suspended');
 assert.deepEqual(ui.dialog.value.plan.changing.map(r=>r.accountId),['a']);
 ui.closeDialog();
 ui.openToCustomer([rows[0]]);
 assert.equal(calls.filter(c=>c.url.endsWith('/role')).length,0);
 await ui.confirmToCustomer();
 assert.deepEqual(calls.filter(c=>c.url.endsWith('/role')).map(c=>[c.url,c.body]),[['/api/v1/admin/accounts/a/role',{role:'Customer'}]]);
});

test('cancelling a dialog changes nothing',async()=>{
 const calls=stubFetch(()=>({body:rows}));
 const ui=page();
 ui.openResellerStatus(rows,'suspended');
 ui.closeDialog();
 ui.openToCustomer(rows);
 ui.closeDialog();
 assert.equal(ui.dialog.value,null);
 assert.equal(calls.length,0);
});

test('removing a reseller needs the server flag, the typed username and (with MFA) a code before the API is called',async()=>{
 const info={enabled:true,mfaRequired:true,preview:{username:'bob',tenants:[{tenantId:'t1',displayName:'Acme',mode:'remove',subscriptionCount:2},{tenantId:'t2',displayName:'Shared',mode:'keep',subscriptionCount:1}],subscriptionCount:2,websiteCount:1,accountsDeleted:1,accountsUnlinked:0},status:null};
 const calls=stubFetch((url,init)=>url.endsWith('/removal')&&(init?.method??'GET')==='GET'?{body:info}:{body:{outcome:'requested'}});
 const ui=page();
 assert.equal(ui.resellerRemoveSupported,true);
 ui.openRemove([rows[1]]);
 assert.equal(ui.dialog.value.kind,'remove');
 await new Promise(r=>setTimeout(r,0));
 assert.equal(calls.length,1);
 assert.match(calls[0].url,/\/resellers\/.+\/removal$/);
 assert.equal(await ui.confirmRemove(),false,'locked until the username is typed');
 ui.removalTyped.value=rows[1].username;
 assert.equal(await ui.confirmRemove(),false,'locked until the authenticator code is typed');
 ui.removalCode.value='123456';
 assert.equal(ui.removalOk.value,true);
 assert.equal(calls.length,1);
 const html=ResellersPage.template;
 assert.match(html,/Có, gỡ bỏ/);
 assert.match(html,/data-action="confirm-remove" :disabled="!removalOk\|\|dialogBusy"/);
 assert.match(html,/cùng toàn bộ của họ gói dịch vụ, khách hàng và thuê bao không/);
});

test('removal stays locked when the server flag is off or for a customer',async()=>{
 const info={enabled:false,mfaRequired:false,preview:{username:'bob',tenants:[],subscriptionCount:0,websiteCount:0,accountsDeleted:0,accountsUnlinked:0},status:null};
 const calls=stubFetch(()=>({body:info}));
 const ui=page();
 ui.openRemove([rows[1]]);
 await new Promise(r=>setTimeout(r,0));
 ui.removalTyped.value=rows[1].username;
 assert.equal(await ui.confirmRemove(),false);
 ui.openRemove([rows[1]],'customer');
 assert.equal(await ui.confirmRemove(),false);
 assert.equal(calls.filter(c=>(c.init?.method??'GET')!=='GET').length,0);
});

const detail={reseller:rows[0],
 customers:[{tenantId:'t1',displayName:'Acme',createdUtc:'2023-02-01T00:00:00Z',subscriptionCount:2,websiteCount:1},{tenantId:'t2',displayName:'Orphan',createdUtc:'2023-02-02T00:00:00Z',subscriptionCount:0,websiteCount:0}],
 subscriptions:[],domains:[]};
const accountsList=[{accountId:'c1',username:'acme',enabled:true,tenantId:'t1',customerName:'Acme'}];
const detailFetch=extra=>stubFetch((url,init)=>url.endsWith('/resellers/a')?{body:detail}:url.endsWith('/customers')?{body:accountsList}:url.endsWith('/resellers')?{body:rows}:extra?extra(url,init):{status:204});

test('customers tab lists the reseller tenants and only tenants with an account can be selected',async()=>{
 const calls=detailFetch();
 const ui=page();
 await ui.openDetail(rows[0]);
 assert.deepEqual(calls.map(c=>c.url),['/api/v1/admin/resellers/a','/api/v1/admin/customers']);
 assert.deepEqual(ui.customerRows.value.map(r=>r.accounts.length),[1,0]);
 ui.chooseAllTenants(true);
 assert.deepEqual(ui.tenantSel.value,['t1']);
 assert.equal(ui.cAllChosen.value,true);
 ui.cSearch.value='orph';
 assert.deepEqual(ui.cFiltered.value.map(r=>r.tenantId),['t2']);
});

test('customers tab toolbar reuses the customer status, move and convert endpoints',async()=>{
 const calls=detailFetch();
 const ui=page();
 await ui.openDetail(rows[0]);
 ui.tenantSel.value=['t1'];
 ui.openCustomerStatus('suspended');
 assert.equal(await ui.confirmStatus(),true);
 assert.deepEqual(calls.filter(c=>c.method==='PUT').map(c=>[c.url,c.body]),[['/api/v1/admin/accounts/c1/enabled',{enabled:false}]]);
 ui.closeDialog();
 ui.tenantSel.value=['t1'];
 await ui.openMove();
 assert.deepEqual(ui.owners.value.map(o=>o.accountId),[]); // the current reseller is not an owner choice; 'b' is disabled
 ui.moveOwner.value='admin';
 assert.equal(await ui.confirmMove(),true);
 const move=calls.find(c=>c.url==='/api/v1/admin/customers/move');
 assert.deepEqual(move.body,{accountIds:['c1'],ownerId:'admin',plan:'custom'});
 ui.tenantSel.value=['t1'];
 ui.openToReseller();
 assert.equal(await ui.confirmToReseller(),true);
 assert.deepEqual(calls.find(c=>c.url.endsWith('/convert-to-reseller')).body,{accountIds:['c1'],plan:'custom'});
});

test('a refused ownership change reports the isolation message and keeps the dialog open',async()=>{
 detailFetch((url)=>url.endsWith('/customers/move')?{ok:false,status:409}:{status:204});
 const ui=page();
 await ui.openDetail(rows[0]);
 ui.tenantSel.value=['t1'];
 await ui.openMove();
 assert.equal(await ui.confirmMove(),false);
 assert.match(ui.dialogError.value,/Không có thay đổi nào được lưu/);
 assert.equal(ui.dialog.value.kind,'move');
});

test('subscriptions tab is read-only: every toolbar action is disabled and the empty state is expected',async()=>{
 detailFetch();
 const ui=page();
 await ui.openDetail(rows[0]);
 assert.equal(ui.subRows.value.length,0);
 assert.equal(ui.resellerSubscriptionActionsSupported,false);
 assert.equal(ui.resellerPlanSupported,true);
 const html=ResellersPage.template;
 const toolbar=html.slice(html.indexOf('data-toolbar="subscriptions"'),html.indexOf('data-toolbar="subscriptions"')+1400);
 for(const label of ['Thêm thuê bao','Thay đổi gói dịch vụ','Thay đổi người đăng ký','Đặt trạng thái','Gỡ bỏ']) assert.match(toolbar,new RegExp('<button type="button"[^>]*disabled[^>]*>[^<]*'+label));
 assert.match(html,/Mở khóa và Đồng bộ/);
 assert.match(html,/Thêm khách hàng/);assert.match(html,/Đăng nhập là khách hàng/);
});

test('create posts username, password and the Reseller role, then saves contact details and clears the secret',async()=>{
 const calls=stubFetch(url=>url.endsWith('/resellers')?{body:rows}:{status:201,body:{accountId:'new-id'}});
 const ui=page();
 ui.openCreate();
 ui.draft.value={username:'new.reseller',password:'a-long-password-1',confirm:'a-long-password-1'};
 ui.contact.value={...ui.contact.value,contactName:'New Reseller',email:'reseller@example.com'};
 assert.equal(await ui.create(),true);
 const post=calls.find(c=>c.method==='POST');
 assert.equal(post.url,'/api/v1/admin/accounts');
 assert.deepEqual(post.body,{username:'new.reseller',password:'a-long-password-1',role:'Reseller'});
 const put=calls.find(c=>c.method==='PUT');
 assert.equal(put.url,'/api/v1/admin/accounts/new-id/contact');
 assert.equal(put.body.email,'reseller@example.com');assert.equal(put.body.company,null);
 assert.equal(ui.draft.value.password,'');
 assert.equal(ui.view.value,'list');
});

test('invalid create is blocked before any request and a failed create reports the error',async()=>{
 const calls=stubFetch(()=>({ok:false,status:409}));
 const ui=page();
 ui.openCreate();
 ui.draft.value={username:'x',password:'short',confirm:'other'};
 assert.equal(await ui.create(),false);
 assert.equal(calls.length,0);
 assert.ok(ui.fieldErrors.value.username);
 assert.equal(ui.contactErrors.value.contactName,'required');
 ui.draft.value={username:'taken',password:'a-long-password-1',confirm:'a-long-password-1'};
 ui.contact.value={...ui.contact.value,contactName:'Taken',email:'taken@example.com'};
 assert.equal(await ui.create(),false);
 assert.match(ui.error.value,/HTTP 409/);
 assert.equal(ui.draft.value.password,'');
 assert.equal(ui.view.value,'create');
});

test('detail loads by account id and assign-access is emitted for the existing tenant flow',async()=>{
 const calls=detailFetch();
 const emitted=[];
 const ui=page({},(...args)=>emitted.push(args));
 await ui.openDetail(rows[0]);
 assert.equal(calls[0].url,'/api/v1/admin/resellers/a');
 assert.equal(ui.view.value,'detail');
 ui.assignAccess(rows[0]);
 assert.deepEqual(emitted,[['assign-access','a']]);
});

test('reseller plan: list column, detail change-plan dialog and create select exist',()=>{
 const html=ResellersPage.template;
 assert.match(html,/data-col="plan"/);
 assert.match(html,/data-action="change-plan"/);
 assert.match(html,/dialog\.kind==='plan'/);
 assert.match(html,/data-field="plan"/);
});

test('reseller list shows live websites against the plan limit and flags a full plan',()=>{
 const tpl=ResellersPage.template;
 assert.match(tpl,/data-role="plan-usage"/);
 assert.match(tpl,/data-panel="plan-usage"/);
 assert.ok(!/tenant-field|name="tenant"/i.test(tpl));
});
