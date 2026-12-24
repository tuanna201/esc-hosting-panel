import {test} from 'node:test';
import assert from 'node:assert/strict';
import {compile} from 'vue';
import reset from '../src/PasswordReset.js';

test('reset form validates confirmation and clears secrets on success',async t=>{
 compile(reset.template,{onError:e=>{throw e}});
 const events=[];
 const f=reset.setup({lang:'vi',initialUsername:'demo'},{emit:(...args)=>events.push(args)});
 const request=t.mock.method(globalThis,'fetch',async(url,options)=>{
  assert.equal(url,'/api/v1/auth/reset-password');
  assert.equal(options.method,'POST');
  assert.equal(options.cache,'no-store');
  assert.equal(JSON.parse(options.body).username,'demo');
  return new Response(null,{status:204});
 });
 f.password.value='disposable-password';
 f.recovery.value='A'.repeat(32);
 f.otp.value='123456';
 await f.reset();
 assert.equal(request.mock.callCount(),0);
 f.confirm.value=f.password.value;
 await Promise.all([f.reset(),f.reset()]);
 assert.equal(request.mock.callCount(),1);
 assert.deepEqual(events,[['changed','demo']]);
 for(const field of [f.password,f.confirm,f.otp,f.recovery])assert.equal(field.value,'');
});

test('failed verification and throttling never announce a password change',async t=>{
 let status=401;
 t.mock.method(globalThis,'fetch',async()=>new Response(null,{status}));
 const events=[];
 const f=reset.setup({lang:'en',initialUsername:'demo'},{emit:event=>events.push(event)});
 f.password.value=f.confirm.value='disposable-password';
 await f.reset();
 assert.match(f.error.value,/both codes/);
 status=429;
 await f.reset();
 assert.match(f.error.value,/one minute/);
 assert.deepEqual(events,[]);
});
