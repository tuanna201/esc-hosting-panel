import test from 'node:test';
import assert from 'node:assert/strict';
import {filterSites,siteStatus,needsReadyJob,tools} from '../src/SiteCards.js';
import {tileItems,toolIcons} from '../src/ToolTiles.js';
import {crumbs} from '../src/pleskPage.js';
import Sub from '../src/SubscriptionsPage.js';

const sites=[
 {siteId:'1',hostname:'shop.example.vn',siteName:'Shop',serverId:'srv-a',jobState:'succeeded'},
 {siteId:'2',hostname:'blog.example.vn',siteName:'Blog',serverId:'srv-b',jobState:'queued'},
 {siteId:'3',hostname:'old.example.vn',siteName:'Old',serverId:'srv-a',jobState:'succeeded',deprovisionedUtc:'2026-01-01T00:00:00Z'},
 {siteId:'4',hostname:'gone.example.vn',siteName:'Gone',serverId:'srv-a',jobState:'succeeded',leaseExpired:true}
];
test('status prefers removed, then expired, then job state',()=>{
 assert.deepEqual(sites.map(siteStatus),['succeeded','queued','removed','expired']);
});
test('filter by text across domain, website and server, and by status',()=>{
 assert.deepEqual(filterSites(sites,'SHOP','').map(s=>s.siteId),['1']);
 assert.deepEqual(filterSites(sites,'srv-b','').map(s=>s.siteId),['2']);
 assert.deepEqual(filterSites(sites,'','removed').map(s=>s.siteId),['3']);
 assert.deepEqual(filterSites(sites,'srv-a','succeeded').map(s=>s.siteId),['1']);
 assert.equal(filterSites(sites,'  ','').length,4);
 assert.deepEqual(filterSites(null,'x',''),[]);
});
test('SSL and hosting settings need a finished website job, other tools do not',()=>{
 assert.ok(needsReadyJob('ssl')&&needsReadyJob('settings'));
 for(const id of ['files','databases','backup','transfer','redirects','protected','github','stats','domains','scheduled'])assert.ok(!needsReadyJob(id),id);
});
test('websites list keeps every existing tool and no unsupported ones',()=>{
 assert.deepEqual(tools.map(t=>t[0]),['files','databases','ssl','settings','domains','backup','transfer','scheduled','redirects','protected','github','stats']);
 assert.equal(tools.filter(t=>['dns','mail','wp'].includes(t[0])).length,0);
});
test('tile items accept both tool shapes, localise and mark disabled/chosen',()=>{
 const a=tileItems([['ssl',toolIcons.ssl,'SSL vi','SSL en'],['github',toolIcons.github,'GitHub']],{disabledIds:['ssl'],chosenId:'github',lang:'en'});
 assert.deepEqual(a.map(i=>[i.id,i.label,i.disabled,i.chosen]),[['ssl','SSL en',true,false],['github','GitHub',false,true]]);
 const b=tileItems([['files','Các tập tin','Files'],['stats','Thống kê','Statistics']],{lang:'vi'});
 assert.deepEqual(b.map(i=>i.label),['Các tập tin','Thống kê']);
 assert.ok(b.every(i=>i.icon));
});
test('breadcrumb: default trail unchanged, custom last label, and a short trail without a domain',()=>{
 assert.deepEqual(crumbs('a.vn','vi').map(c=>c.label),['Trang chủ','Thuê bao','a.vn','Website & Miền']);
 assert.deepEqual(crumbs('a.vn','en','Redirects').map(c=>c.label),['Home','Subscriptions','a.vn','Redirects']);
 assert.deepEqual(crumbs('', 'vi',undefined,true).map(c=>c.page),['home','websites']);
});
test('subscription detail has a working Users tab backed by sub-users',()=>{
 assert.ok(Sub.template.includes('data-tab="users"')&&Sub.template.includes('<SubUsers'));
 assert.ok(!Sub.template.includes('class="domain-tools"'));
});
