import test from 'node:test';
import assert from 'node:assert/strict';
import {compile} from 'vue';
import Ftp,{filterAccounts,availableProtocols,disablePayload,savePayload,validLogin,normalizeHome,ftpStatus,sortRows,passwordStrength,createPayload,updatePayload,homeLabel} from '../src/ftpAccounts.js';
import Db,{filterDatabases} from '../src/DatabasesPage.js';
import {crumbs,pageOf} from '../src/pleskPage.js';

const rows=[{accessId:'1',protocol:'ftp',loginName:'n2u_ftp',listenPort:21001,enabled:true,homeDir:'uploads',permission:'readwrite'},{accessId:'2',protocol:'sftp',loginName:'n2u_ssh',listenPort:null,enabled:false,hasSshKey:true}];

test('breadcrumb follows Home > Subscriptions > domain > Websites & Domains',()=>{
 assert.deepEqual(crumbs('n2u.com.vn','vi').map(c=>c.label),['Trang chủ','Thuê bao','n2u.com.vn','Website & Miền']);
 assert.deepEqual(crumbs('n2u.com.vn','vi').map(c=>c.page),['home','subscriptions','websites','websites']);
});
test('templates compile',()=>{
 assert.equal(typeof compile(Ftp.template),'function');
 assert.equal(typeof compile(Db.template),'function');
});
test('ftp list filters and pages',()=>{
 assert.deepEqual(filterAccounts(rows,'ssh').map(r=>r.accessId),['2']);
 assert.deepEqual(filterAccounts(rows,'upload').map(r=>r.accessId),['1']);
 assert.deepEqual(filterAccounts(rows,'ftps').map(r=>r.accessId),['1']);
 assert.equal(pageOf(rows,1,5).page,1);
 assert.equal(pageOf(rows,'all',0).rows.length,2);
});
test('FTPS accounts can always be added, SFTP only while no profile exists',()=>{
 assert.deepEqual(availableProtocols(rows),['ftp']);
 assert.deepEqual(availableProtocols([rows[0]]),['ftp','sftp']);
 assert.deepEqual(availableProtocols([]),['ftp','sftp']);
});
test('ftp login and home directory rules mirror the server',()=>{
 for(const ok of ['abc','web_01','A-b_c9'])assert.ok(validLogin(ok),ok);
 for(const bad of ['','ab','1abc','_abc','a'.repeat(21),'a b c','admin','Guest','ftp','a.b'])assert.ok(!validLogin(bad),bad);
 assert.equal(normalizeHome(''),'');assert.equal(normalizeHome('/'),'');assert.equal(normalizeHome('/uploads/'),'uploads');assert.equal(normalizeHome('a//b'),'a/b');
 for(const bad of ['..','../x','a/../b','./a','a\\b','C:/x','//srv/share','con','a/NUL','aux.txt','trail.','a/ lead','.esc-identities','bad*name','a/b/c/d/e/f/g/h/i/j/k/l/m','x'.repeat(201)])
  assert.equal(normalizeHome(bad),null,bad);
});
test('status, sorting, labels and strength helpers',()=>{
 assert.equal(ftpStatus({protocol:'ftp',enabled:true,passwordPending:true}),'awaiting');
 assert.equal(ftpStatus({protocol:'ftp',enabled:true}),'active');
 assert.equal(ftpStatus({protocol:'ftp',enabled:false}),'suspended');
 assert.equal(ftpStatus({protocol:'ftp',enabled:false,removing:true}),'removing');
 assert.deepEqual(sortRows([{loginName:'b'},{loginName:'A'}],'name','asc').map(r=>r.loginName),['A','b']);
 assert.deepEqual(sortRows([{loginName:'b'},{loginName:'A'}],'name','desc').map(r=>r.loginName),['b','A']);
 assert.equal(homeLabel({protocol:'ftp',homeDir:''}),'/');assert.equal(homeLabel({protocol:'ftp',homeDir:'x/y'}),'/x/y');
 assert.equal(passwordStrength('abc').score,0);assert.ok(passwordStrength('Abcdefghij1!Klmnopqrstu2@').score>=2);
});
test('create and update payloads carry no password and no tenant',()=>{
 assert.deepEqual(createPayload({loginName:' shop ',homeDir:'/uploads/',permission:'read',enabled:true,password:'x'}),{loginName:'shop',homeDir:'uploads',permission:'read',enabled:true});
 assert.deepEqual(updatePayload({homeDir:'a/b',permission:'weird',password:'x'}),{homeDir:'a/b',permission:'readwrite'});
 assert.ok(!('password' in createPayload({loginName:'a'}))&&!('tenantId' in createPayload({loginName:'a'})));
});
test('ftp page offers add, bulk actions, drawer, confirmation and one-time password controls',()=>{
 for(const part of ['data-action="remove"','data-action="enable"','data-action="disable"','data-action="resetPassword"','data-dialog="ftp-account"','data-dialog="ftp-confirm"','data-strength','ftp-password'])
  assert.ok(Ftp.template.includes(part),part);
 assert.ok(!/type="password"[^>]*v-model/.test(Ftp.template),'no typed password field');
});
test('remove keeps login and port, never sends a key, and only turns access off',()=>{
 assert.deepEqual(disablePayload(rows[0]),{protocol:'ftp',loginName:'n2u_ftp',sshPublicKey:null,listenPort:21001,enabled:false});
 assert.deepEqual(disablePayload(rows[1]),{protocol:'sftp',loginName:'n2u_ssh',sshPublicKey:null,listenPort:null,enabled:false});
});
test('save payload matches the existing API contract and carries no tenant',()=>{
 assert.deepEqual(savePayload({protocol:'ftp',loginName:' a_b ',listenPort:'21005',enabled:false,sshPublicKey:'x'}),{protocol:'ftp',loginName:'a_b',sshPublicKey:null,listenPort:21005,enabled:false});
 assert.deepEqual(savePayload({protocol:'sftp',loginName:'a_b',sshPublicKey:' ssh-ed25519 AAA ',listenPort:21000,enabled:true}),{protocol:'sftp',loginName:'a_b',sshPublicKey:'ssh-ed25519 AAA',listenPort:null,enabled:true});
});
test('database filter by name or login',()=>{
 const d=[{databaseName:'n2u_db',loginName:'n2u_db'},{databaseName:'shop',loginName:'u_shop'}];
 assert.equal(filterDatabases(d,'SHOP').length,1);
 assert.equal(filterDatabases(d,'').length,2);
});
test('unsupported database tiles are disabled and no tenant field is rendered',()=>{
 const src=Db.template;
 for(const label of ['Xuất kết xuất','Nhập kết xuất','Sao chép cơ sở dữ liệu','Kiểm tra và sửa chữa'])
  assert.match(src,new RegExp('<button type="button" class="tile" disabled[^>]*><span class="tile-icon">[^<]*</span>\\{\\{t\\(\''+label));
 assert.ok(!/tenant/i.test(src)&&!/tenant/i.test(Ftp.template));
});

import AdminDomains from '../src/AdminDomainList.js';
import Subscriptions from '../src/SubscriptionsPage.js';
test('domains page: bulk status, DNS warning and disabled remove; subscriptions page: advanced filters',()=>{
 assert.equal(typeof compile(AdminDomains.template),'function');
 assert.equal(typeof compile(Subscriptions.template),'function');
 assert.match(AdminDomains.template,/data-action="set-status"/);
 assert.match(AdminDomains.template,/data-role="dns-warning"/);
 assert.match(AdminDomains.template,/data-action="dns-check"/);
 assert.match(AdminDomains.template,/data-action="remove" :disabled="!canRemove"/);
 assert.match(AdminDomains.template,/data-action="confirm-remove"/);
 assert.match(AdminDomains.template,/'DELETE'|data-role="remove-results"/);
 assert.ok(!/type="radio" name="domain-site"/.test(AdminDomains.template));
 for(const key of ['adv.name','adv.planId','adv.usage','adv.removal','adv.provider','adv.subscriber'])
  assert.ok(Subscriptions.template.includes('v-model="'+key+'"'),key);
 assert.ok(!/tenant-field|name="tenant"/i.test(AdminDomains.template));
});
