import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {compile} from 'vue';
import Page,{connectionBody,formError,summaryRows,creatable,errorText} from '../src/PleskImportPage.js';
import {helpText} from '../src/panelNavigation.js';

test('template compiles and never renders the key',()=>{
 assert.equal(typeof compile(Page.template),'function');
 assert.match(Page.template,/type="password"/);
 assert.doesNotMatch(Page.template,/\{\{\s*form\.apiKey/);
});
test('form validation',()=>{
 const ok={host:'plesk.example.com',port:8443,apiKey:'abc123'};
 assert.equal(formError(ok),'');
 assert.equal(formError({...ok,host:''}),'host');
 assert.equal(formError({...ok,host:'a/b'}),'host');
 assert.equal(formError({...ok,port:70000}),'port');
 assert.equal(formError({...ok,apiKey:''}),'key');
 assert.equal(formError({...ok,apiKey:'a b'}),'key');
});
test('requests are HTTPS only and trim the host',()=>{
 const body=connectionBody({host:' plesk.example.com ',port:'8443',apiKey:'k'},{confirm:true});
 assert.deepEqual(body,{host:'plesk.example.com',port:8443,https:true,apiKey:'k',confirm:true});
});
test('summary and creatable counts',()=>{
 const items=[{kind:'customer',action:'create'},{kind:'customer',action:'create'},{kind:'plan',action:'conflict'}];
 assert.deepEqual(summaryRows(items),[{kind:'customer',action:'create',count:2},{kind:'plan',action:'conflict',count:1}]);
 assert.equal(creatable(items),2);
});
test('error codes have Vietnamese and English text',()=>{
 assert.match(errorText('host_not_allowed','vi'),/danh sách/);
 assert.match(errorText('unauthorized','en'),/rejected/);
 assert.equal(errorText('nope','vi'),null);
});
test('page is admin-only and wired into the navigation',()=>{
 const src=readFileSync(new URL('../src/main.js',import.meta.url),'utf8');
 assert.match(src,/\{id:'pleskImport'[^}]*admin:true\}/);
 assert.match(src,/page==='pleskImport' && principal\?\.role==='Admin'/);
 assert.match(helpText('pleskImport','vi'),/Plesk/);
});
