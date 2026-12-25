import test from 'node:test';
import assert from 'node:assert/strict';
import {compile} from 'vue';
import ContactFields from '../src/ContactFields.js';
import ContactPanel from '../src/ContactPanel.js';
import ResellersPage from '../src/ResellersPage.js';
import CustomerOnboarding from '../src/CustomerOnboarding.js';
import CustomerWorkspace from '../src/CustomerWorkspace.js';
import {contactPayload,emptyContact,fromServer,isEmail,validateContact} from '../src/contactProfile.js';

const good={...emptyContact(),contactName:'Tuấn',email:'tuan@esc.vn'};

test('contact name and a well-formed email are required',()=>{
 assert.deepEqual(validateContact(good),{});
 assert.equal(validateContact({...good,contactName:'  '}).contactName,'required');
 assert.equal(validateContact({...good,email:''}).email,'required');
 for(const bad of ['a','a@b','a b@c.vn','a@@c.vn','<x>@c.vn','a@c.vn,b@c.vn'])assert.equal(isEmail(bad),false,bad);
 assert.equal(validateContact({...good,email:'nope'}).email,'invalid');
});
test('limits, control characters, phone and country are checked',()=>{
 assert.equal(validateContact({...good,company:'x'.repeat(201)}).company,'long');
 assert.equal(validateContact({...good,city:'a\nb'}).city,'invalid');
 assert.equal(validateContact({...good,city:'a\u0007b'}).city,'invalid');
 assert.deepEqual(validateContact({...good,address:'1 Hue\nHà Nội',extraInfo:'a\nb'}),{});
 assert.equal(validateContact({...good,phone:'call me'}).phone,'invalid');
 assert.deepEqual(validateContact({...good,phone:'+84 (24) 3999-0000',country:'VN'}),{});
 assert.equal(validateContact({...good,country:'VNM'}).country,'invalid');
});
test('payload trims and sends null for empty fields; server data fills the form',()=>{
 const p=contactPayload({...good,contactName:' Tuấn ',company:'  ',country:''});
 assert.equal(p.contactName,'Tuấn');assert.equal(p.company,null);assert.equal(p.country,null);
 assert.deepEqual(Object.keys(p).sort(),Object.keys(emptyContact()).sort());
 assert.equal(fromServer({contactName:'A',city:null,evil:'x'}).city,'');
 assert.equal('evil' in fromServer({evil:'x'}),false);
});
test('components compile and the e-mail activation option stays disabled',()=>{
 for(const c of [ContactFields,ContactPanel,ResellersPage,CustomerOnboarding,CustomerWorkspace])
  assert.equal(typeof compile(c.template),'function');
 assert.match(ContactFields.template,/type="checkbox" disabled/);
 assert.doesNotMatch(ResellersPage.template,/backend chưa lưu thông tin liên hệ/);
});
