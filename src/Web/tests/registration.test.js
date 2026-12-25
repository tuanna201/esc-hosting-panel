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

for(const mode of ['account','invalid','domain','temporary','retry']){
 test('customer registration: '+mode,async t=>{
  const calls=[];
  t.mock.method(globalThis,'fetch',async(path,options)=>{
   calls.push({path,options});
   if(mode==='retry'&&calls.length===6)return Response.json({}, {status:503});
   return Response.json({accountId:'a',subscriptionId:'s',siteId:'w'});
  });
  const f=form.setup({lang:'vi',token:'test'}, {emit(){}});
  f.username.value='demo';f.customerName.value='Demo';f.generate();
  assert.ok(f.password.value.length>=16);
  f.hosting.value=mode!=='account';f.serverId.value='win';f.planId.value='p';
  f.hostname.value=mode==='invalid'?'https://invalid':'Site.Example.com';
  f.temporary.value=mode==='temporary';f.zone.value='demo.example.com';
  await f.submit();
  if(mode==='invalid'){assert.equal(calls.length,0);return;}
  if(mode==='retry'){
   assert.ok(f.error.value);
   await f.submit();
   assert.equal(calls[5].options.headers['Idempotency-Key'],calls[6].options.headers['Idempotency-Key']);
  }
  assert.equal(f.outcome.value.tenantId,'demo');
  assert.equal(f.password.value,'');
  assert.equal(calls.length,mode==='account'?3:mode==='retry'?7:6);
  if(mode==='account')return;
  const body=JSON.parse(calls.at(-1).options.body);
  assert.equal(body.subscriptionId,'s');
  assert.match(body.hostname,mode==='temporary'?/^demo-[a-f0-9]+\.demo\.example\.com$/:/^site\.example\.com$/);
 });
}
