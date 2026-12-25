import test from 'node:test';
import assert from 'node:assert/strict';
import {chooseServer,visiblePages,percentUsed,pageReads,helpText} from '../src/panelNavigation.js';
test('choose only enabled sole server, preserve explicit selection/auto',()=>{
 const a={serverId:'a',enabled:true}, b={serverId:'b',enabled:true}, disabled={serverId:'c',enabled:false};
 assert.equal(chooseServer([a,disabled],''),'a');
 assert.equal(chooseServer([a,b],''),'');
 assert.equal(chooseServer([a,b],'b'),'b');
 assert.equal(chooseServer([a],'auto'),'auto');
 assert.equal(chooseServer([disabled],'c'),'');
});
test('navigation excludes admin and sign-in-only modules',()=>{
 const groups=[{items:[{id:'home'},{id:'servers',admin:true},{id:'account'}]}];
 assert.deepEqual(visiblePages(groups,{role:'Customer'},false).map(x=>x.id),['home','account']);
 assert.deepEqual(visiblePages(groups,{role:'Admin'},true).map(x=>x.id),['account']);
 assert.deepEqual(visiblePages(groups,null,false).map(x=>x.id),['account']);
});
test('auto-entry is read-only and scope-aware',()=>{
 assert.deepEqual(pageReads('websites','Customer',true,false),['catalog','jobs']);
 assert.deepEqual(pageReads('backup','Customer',false,false),[]);
 assert.deepEqual(pageReads('servers','Customer',true,false),[]);
 assert.deepEqual(pageReads('servers','Admin',false,false),['servers']);
 assert.deepEqual(pageReads('websites','Admin',true,true),[]);
 assert.deepEqual(pageReads('recovery','Admin',true,false),[]);
});
test('unknown or invalid resource samples stay unknown',()=>{
 assert.equal(percentUsed(2,8),75);assert.equal(percentUsed(0,0),null);
 assert.equal(percentUsed(null,8),null);assert.equal(percentUsed(9,8),null);
 assert.equal(percentUsed(8,8),0);
});
test('help available in both languages',()=>{assert.match(helpText('backup','en'),/checksums/);assert.match(helpText('backup','vi'),/checksum/);});
