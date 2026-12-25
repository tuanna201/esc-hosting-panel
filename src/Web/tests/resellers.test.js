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

test('list, status change and convert use the audited account endpoints',async()=>{
 const calls=stubFetch(url=>url.endsWith('/resellers')?{body:rows}:{status:204});
 const ui=page();
 await ui.loadList();
 assert.equal(ui.rows.value.length,2);
 assert.equal(calls[0].url,'/api/v1/admin/resellers');
 assert.equal(calls[0].auth,'Bearer t');
 // Already-active rows are skipped; only the disabled one is enabled.
 await ui.setStatus(rows,true);
 const put=calls.filter(c=>c.method==='PUT');
 assert.deepEqual(put.map(c=>[c.url,c.body]),[['/api/v1/admin/accounts/b/enabled',{enabled:true}]]);
 await ui.convert([rows[0]]);
 assert.deepEqual(calls.filter(c=>c.url.endsWith('/role')).map(c=>[c.url,c.body]),[['/api/v1/admin/accounts/a/role',{role:'Customer'}]]);
});

test('declined confirmation changes nothing',async()=>{
 const calls=stubFetch(()=>({body:rows}));
 const ui=page();
 globalThis.window.confirm=()=>false;
 assert.equal(await ui.setStatus(rows,false),false);
 assert.equal(await ui.convert(rows),false);
 globalThis.window.confirm=()=>true;
 assert.equal(calls.length,0);
});

test('create posts only username, password and the Reseller role, then clears the secret',async()=>{
 const calls=stubFetch(url=>url.endsWith('/resellers')?{body:rows}:{status:201,body:{}});
 const ui=page();
 ui.openCreate();
 ui.draft.value={username:'new.reseller',password:'a-long-password-1',confirm:'a-long-password-1'};
 assert.equal(await ui.create(),true);
 const post=calls.find(c=>c.method==='POST');
 assert.equal(post.url,'/api/v1/admin/accounts');
 assert.deepEqual(post.body,{username:'new.reseller',password:'a-long-password-1',role:'Reseller'});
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
 ui.draft.value={username:'taken',password:'a-long-password-1',confirm:'a-long-password-1'};
 assert.equal(await ui.create(),false);
 assert.match(ui.error.value,/HTTP 409/);
 assert.equal(ui.draft.value.password,'');
 assert.equal(ui.view.value,'create');
});

test('detail loads by account id and assign-access is emitted for the existing tenant flow',async()=>{
 const detail={reseller:rows[0],customers:[],subscriptions:[],domains:[]};
 const calls=stubFetch(()=>({body:detail}));
 const emitted=[];
 const ui=page({},(...args)=>emitted.push(args));
 await ui.openDetail(rows[0]);
 assert.equal(calls[0].url,'/api/v1/admin/resellers/a');
 assert.equal(ui.view.value,'detail');
 ui.assignAccess(rows[0]);
 assert.deepEqual(emitted,[['assign-access','a']]);
});
