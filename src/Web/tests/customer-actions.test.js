import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { planCustomerStatus, applyCustomerStatus, customerStatusOf, customerProvider, customerRemoveSupported, customerMoveSupported, customerConvertSupported, customerImpersonateSupported } from '../src/customerActions.js';

const rows=[{accountId:'a',enabled:true},{accountId:'b',enabled:false},{accountId:'c',enabled:true}];

test('status plan skips customers already in the target state',()=>{
 const p=planCustomerStatus(rows,'suspended');
 assert.deepEqual(p.changing.map(r=>r.accountId),['a','c']);
 assert.deepEqual(p.unchanged.map(r=>r.accountId),['b']);
 assert.equal(customerStatusOf(rows[1]),'suspended');
 assert.throws(()=>planCustomerStatus(rows,'deleted'));
});
test('status apply calls the enabled API only for changing rows and reports each outcome',async()=>{
 const calls=[];
 const send=async(id,enabled)=>{calls.push([id,enabled]);if(id==='c')throw new Error('HTTP 500');};
 const res=await applyCustomerStatus(planCustomerStatus(rows,'suspended'),send);
 assert.deepEqual(calls,[['a',false],['c',false]]);
 assert.equal(res.find(r=>r.accountId==='a').ok,true);
 assert.equal(res.find(r=>r.accountId==='b').skipped,true);
 const c=res.find(r=>r.accountId==='c');
 assert.equal(c.ok,false);assert.match(c.error,/HTTP 500/);
});
test('activating sends enabled=true',async()=>{
 const calls=[];
 await applyCustomerStatus(planCustomerStatus(rows,'active'),async(id,e)=>{calls.push([id,e]);});
 assert.deepEqual(calls,[['b',true]]);
});
test('provider shows the reseller names or the fallback label',()=>{
 assert.equal(customerProvider({resellerNames:'dai-ly-1'},'Quản trị viên'),'dai-ly-1');
 assert.equal(customerProvider({resellerNames:null},'Quản trị viên'),'Quản trị viên');
});
test('unsafe actions stay disabled',()=>{
 assert.equal(customerRemoveSupported,false);
 assert.equal(customerMoveSupported,false);
 assert.equal(customerConvertSupported,false);
 assert.equal(customerImpersonateSupported,false);
});
test('customers list template: Plesk toolbar, columns, disabled actions, no Tenant wording',()=>{
 const src=readFileSync(new URL('../src/main.js',import.meta.url),'utf8');
 const a=src.indexOf('class="customer-page"'),b=src.indexOf('<details class="advanced-accounts">');
 const tpl=src.slice(a,b);
 for(const s of ['Thêm khách hàng','Chuyển đổi sang Đại lý','Di chuyển đến','Trạng Thái Thay Đổi','Gỡ bỏ','Thuê bao','Ngày thiết đặt','Nhà cung cấp','Đăng nhập là khách hàng'])assert.ok(tpl.includes(s),s);
 for(const act of ['login-as'])assert.match(tpl,new RegExp('data-action="'+act+'" disabled'));
 assert.match(tpl,/data-dialog="customer-move"/);
 assert.match(tpl,/data-action="confirm-move" :disabled="!customerMoveSupported"/);
 for(const s of ['Chuyển các khách hàng sang một chủ sở hữu khác','Lựa chọn một chủ sở hữu'])assert.ok(tpl.includes(s),s);
 assert.match(tpl,/data-dialog="customer-convert"/);
 assert.match(tpl,/data-action="confirm-convert" :disabled="!customerConvertSupported"/);
 for(const s of ['Đang chuyển đổi Khách hàng sang Đại lý','Tùy biến','Đồng ý','Hủy bỏ'])assert.ok(tpl.includes(s),s);
 assert.match(tpl,/data-dialog="customer-status"/);
 assert.match(tpl,/data-dialog="customer-remove"/);
 assert.match(tpl,/:disabled="!custCanRemove"/);
 assert.ok(!/window\.confirm/.test(src.slice(src.indexOf('function chooseCustomerStatus'),src.indexOf('const roles='))));
 assert.ok(!/tenant/i.test(tpl.replace(/tenant=data\.tenantId|tenantId|\.tenant\b/g,'')),'no visible Tenant label in customers list');
});
