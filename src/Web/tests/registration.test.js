import {test} from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {compile} from 'vue';
import form from '../src/CustomerOnboarding.js';

test('Vue compiles registration and server controls',()=>{
 const source=readFileSync(new URL('../src/main.js',import.meta.url),'utf8');
 const template=source.split('template:`<main')[1].split('`')[0];
 assert.match(template,/databaseEngineAdmin/);
 for(const html of [form.template,'<main'+template])compile(html,{onError:e=>{throw e;}});
});

test('customer registration: contact is validated before any request',async t=>{
 const calls=[];
 t.mock.method(globalThis,'fetch',async(path)=>{calls.push(path);return Response.json({});});
 const f=form.setup({lang:'vi',token:'test'},{emit(){}});
 f.username.value='demo';f.customerName.value='Demo';f.generate();f.hosting.value=false;
 f.contact.value={...f.contact.value,contactName:'Owner',email:'bad'};
 await f.submit();
 assert.equal(calls.length,0);assert.equal(f.contactErrors.value.email,'invalid');
});

for(const mode of ['account','invalid','domain','temporary','retry']){
 test('customer registration: '+mode,async t=>{
  const calls=[];
  t.mock.method(globalThis,'fetch',async(path,options)=>{
   calls.push({path,options});
   if(mode==='retry'&&calls.length===7)return Response.json({}, {status:503});
   return Response.json({accountId:'a',subscriptionId:'s',siteId:'w'});
  });
  const f=form.setup({lang:'vi',token:'test'}, {emit(){}});
  f.username.value='demo';f.customerName.value='Demo';f.generate();
  f.contact.value={...f.contact.value,contactName:'Demo Owner',email:'owner@example.com'};
  assert.ok(f.password.value.length>=16);
  f.hosting.value=mode!=='account';f.serverId.value='win';f.planId.value='p';
  f.hostname.value=mode==='invalid'?'https://invalid':'Site.Example.com';
  f.temporary.value=mode==='temporary';f.zone.value='demo.example.com';
  await f.submit();
  if(mode==='invalid'){assert.equal(calls.length,0);return;}
  if(mode==='retry'){
   assert.ok(f.error.value);
   await f.submit();
   assert.equal(calls[6].options.headers['Idempotency-Key'],calls[7].options.headers['Idempotency-Key']);
  }
  assert.equal(f.outcome.value.tenantId,'demo');
  assert.equal(f.password.value,'');
  assert.equal(calls.length,mode==='account'?4:mode==='retry'?8:7);
  const contactCall=calls.find(c=>c.path==='/api/v1/admin/accounts/a/contact');
  assert.equal(contactCall.options.method,'PUT');
  assert.equal(JSON.parse(contactCall.options.body).email,'owner@example.com');
  if(mode==='account')return;
  const body=JSON.parse(calls.at(-1).options.body);
  assert.equal(body.subscriptionId,'s');
  assert.match(body.hostname,mode==='temporary'?/^demo-[a-f0-9]+\.demo\.example\.com$/:/^site\.example\.com$/);
 });
}
