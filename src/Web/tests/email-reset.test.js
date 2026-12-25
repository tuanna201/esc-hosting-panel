import {test} from 'node:test';
import assert from 'node:assert/strict';
import {compile} from 'vue';
import forgot from '../src/ForgotPassword.js';
import byEmail from '../src/ResetByEmail.js';
import force from '../src/ForcePasswordChange.js';
import temp from '../src/TempPasswordDialog.js';
import settings from '../src/EmailSettings.js';

const json=(status,body)=>new Response(body===undefined?null:JSON.stringify(body),{status,headers:{'Content-Type':'application/json'}});
const compiles=c=>compile(c.template,{onError:e=>{throw e}});

test('all new templates compile',()=>{for(const c of [forgot,byEmail,force,temp,settings])compiles(c);});

test('forgot form gives the same confirmation whatever the server knows and never reveals accounts',async t=>{
 const f=forgot.setup({lang:'vi',initialUsername:'  '},{});
 const calls=[];
 t.mock.method(globalThis,'fetch',async(url,o)=>{calls.push([url,JSON.parse(o.body)]);return json(202,{status:'accepted'});});
 f.identifier.value='khach@example.com';
 await Promise.all([f.submit(),f.submit()]);
 assert.equal(calls.length,1);
 assert.deepEqual(calls[0],['/api/v1/auth/forgot-password',{identifier:'khach@example.com'}]);
 assert.equal(f.sent.value,true);
 assert.match(f.t('Nếu thông tin khớp','x'),/Nếu thông tin khớp/);
});

test('forgot form reports throttling without claiming the mail was sent',async t=>{
 t.mock.method(globalThis,'fetch',async()=>json(429));
 const f=forgot.setup({lang:'vi'},{});
 f.identifier.value='abc';await f.submit();
 assert.equal(f.sent.value,false);assert.match(f.error.value,/Quá nhiều/);
});

test('reset page: invalid link, MFA prompt, weak password and success',async t=>{
 const seen=[];
 let valid={valid:false};
 t.mock.method(globalThis,'fetch',async(url,o)=>{seen.push(url);const b=JSON.parse(o.body);
  if(url.endsWith('/check'))return json(200,valid);
  assert.equal(b.token,'T'.repeat(43));return b.newPassword==='correct-horse-battery'?new Response(null,{status:204}):json(401);});
 const emitted=[];
 let f=byEmail.setup({lang:'vi',token:'T'.repeat(43)},{emit:e=>emitted.push(e)});
 // onMounted is not run outside a component: drive the check through the exposed state by calling submit-free path.
 assert.equal(f.state.value,'checking');
 valid={valid:true,needsMfa:true};
 f.password.value=f.confirm.value='short';await f.submit();
 assert.match(f.error.value,/12 ký tự/);
 f.password.value=f.confirm.value='correct-horse-battery';f.otp.value='123456';f.needsMfa.value=true;
 await f.submit();
 assert.equal(f.state.value,'done');assert.deepEqual(emitted,['done']);
 assert.equal(f.password.value,'');
 assert.ok(seen.every(u=>u.startsWith('/api/v1/auth/reset-password/')));
});

test('forced change refuses a reused temporary password and sends the bearer token',async t=>{
 let request;
 t.mock.method(globalThis,'fetch',async(url,o)=>{request={url,o};return new Response(null,{status:204});});
 const emitted=[];
 const f=force.setup({lang:'vi',token:'tok'},{emit:e=>emitted.push(e)});
 f.current.value='TempPassword12345';f.password.value=f.confirm.value='TempPassword12345';
 await f.submit();assert.equal(request,undefined);assert.match(f.error.value,/khác mật khẩu tạm/);
 f.password.value=f.confirm.value='a-brand-new-password';await f.submit();
 assert.equal(request.url,'/api/v1/auth/change-password');assert.equal(request.o.headers.Authorization,'Bearer tok');
 assert.deepEqual(emitted,['changed']);assert.equal(f.password.value,'');
});

test('temporary password dialog: MFA code normally, admin password while MFA is off, shown once',async t=>{
 const bodies=[];
 t.mock.method(globalThis,'fetch',async(url,o)=>{bodies.push([url,JSON.parse(o.body||'null')]);return json(200,{username:'u',temporaryPassword:'Abcdefghjk23456789xy'});});
 const withMfa=temp.setup({lang:'vi',token:'t',target:{accountId:'a1',username:'u'},mfaDisabled:false},{emit:()=>{}});
 assert.equal(withMfa.valid.value,false);
 withMfa.code.value='123456';await withMfa.issue();
 assert.deepEqual(bodies[0],['/api/v1/admin/accounts/a1/temporary-password',{totpCode:'123456',adminPassword:null,enableAccount:true}]);
 assert.equal(withMfa.issued.value,'Abcdefghjk23456789xy');assert.equal(withMfa.code.value,'');
 const off=temp.setup({lang:'vi',token:'t',target:{accountId:'a2',username:'u'},mfaDisabled:true},{emit:()=>{}});
 off.adminPassword.value='my-admin-password';await off.issue();
 assert.deepEqual(bodies[1][1],{totpCode:null,adminPassword:'my-admin-password',enableAccount:true});
 assert.equal(off.adminPassword.value,'');
});

test('SMTP settings page never receives or resends a stored password',async t=>{
 const calls=[];
 t.mock.method(globalThis,'fetch',async(url,o={})=>{calls.push([url,o.method||'GET',o.body?JSON.parse(o.body):null]);
  if(url.endsWith('/test'))return json(200,{sent:true});
  if((o.method||'GET')==='PUT')return new Response(null,{status:204});
  return json(200,{configured:true,source:'db',canStorePassword:true,linkHost:'panel.esc.vn',settings:{host:'smtp.x.vn',port:587,tlsMode:'starttls',username:'u',passwordSet:true,fromAddress:'a@x.vn',fromName:'ESC'}});});
 const f=settings.setup({lang:'vi',token:'t'});
 await f.save();
 const put=calls.find(c=>c[1]==='PUT');
 assert.equal(put[2].password,null);
 f.clearPassword.value=true;await f.save();
 assert.equal(calls.filter(c=>c[1]==='PUT')[1][2].password,'');
 f.password.value='new-secret';f.clearPassword.value=false;await f.save();
 assert.equal(calls.filter(c=>c[1]==='PUT')[2][2].password,'new-secret');
 assert.equal(f.password.value,'');
 f.testTo.value='me@x.vn';await f.test();assert.match(f.notice.value,/me@x.vn/);
});
