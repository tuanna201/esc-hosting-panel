import test from 'node:test';
import assert from 'node:assert/strict';
import {explain,stateLabel} from '../src/feedback.js';
test('Login, recovery and stale sessions have distinct advice',()=>{
 assert.match(explain('login','vi'),/mật khẩu/);
 assert.match(explain('recovery','en'),/recovery code/);
 assert.match(explain(Error('HTTP 401'),'vi'),/đăng nhập lại/);
 assert.match(explain(Error('HTTP 401'),'en'),/Sign in again/);
});
test('HTTP and business failures are actionable and unknown details stay private',()=>{
 for(const status of [400,401,403,404,409,413,422,429,500,503,504]){
  for(const lang of ['vi','en'])assert.ok(explain(Error('HTTP '+status),lang).length>30);
 }
 assert.match(explain('website_quota_exceeded','vi'),/hạn mức/);
 assert.doesNotMatch(explain('private details','vi'),/private/);
 assert.equal(stateLabel('succeeded','vi'),'Hoàn tất');
});
