import test from 'node:test';
import assert from 'node:assert/strict';
import {compile} from 'vue';
import TenantPicker,{tenantChoices,tenantPickerVisible,autoTenant} from '../src/TenantPicker.js';
import {needsTenantList} from '../src/panelNavigation.js';

const customer=tenants=>({role:'Customer',tenants});
const admin={role:'Admin',tenants:[]};
const list=[{tenantId:'a',displayName:'Alpha'},{tenantId:'b',displayName:'Beta'}];

test('picker template compiles',()=>assert.equal(typeof compile(TenantPicker.template),'function'));

test('single-tenant account never sees a chooser and gets the tenant automatically',()=>{
 const p=customer(['acme']);
 assert.equal(tenantPickerVisible(p),false);
 assert.equal(autoTenant(p,''),'acme');
 assert.equal(autoTenant(p,'acme'),'');
});

test('multi-tenant account must choose and is never switched automatically',()=>{
 const p=customer(['a','b']);
 assert.equal(tenantPickerVisible(p),true);
 assert.equal(autoTenant(p,''),'');
 assert.deepEqual(tenantChoices(p).map(c=>c.id),['a','b']);
});

test('admin sees customer names only when several tenants exist',()=>{
 assert.equal(tenantPickerVisible(admin,[]),false);
 assert.equal(tenantPickerVisible(admin,list),true);
 assert.equal(tenantChoices(admin,list)[0].label,'Alpha · a');
 assert.equal(autoTenant(admin,'',[list[0]]),'a');
 assert.equal(autoTenant(admin,'',list),'');
});

test('tenant list loads on every tenant page until loaded',()=>{
 for(const page of ['files','databases','backup','transfer','redirects','scheduled','github','websites'])assert.equal(needsTenantList(page,false),true,page);
 assert.equal(needsTenantList('files',true),false);
 assert.equal(needsTenantList('home',false),false);
});
