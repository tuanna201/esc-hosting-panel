import test from 'node:test';
import assert from 'node:assert/strict';
import {isFresh,siteHealth,loadSitePage,SITE_PAGE_SIZE,historyDiskUsed} from '../src/monitoring.js';
const now=Date.parse('2026-12-19T00:00:00Z'),site={siteId:'s',hostname:'example.invalid'};
const issued=(date)=>({state:'issued',hostname:site.hostname,notAfterUtc:date});
const backup={state:'ready',manifestSha256:'a'.repeat(64),createdUtc:'2026-12-18T00:00:00Z',retentionUntilUtc:'2026-12-20T00:00:00Z'};
test('SSL latest by hostname, expired, approaching, unknown',()=>{
 assert.equal(siteHealth(site,[],{orders:[issued('2026-12-01'),issued('2027-02-01')]},now).ssl,'issued-record');
 assert.equal(siteHealth(site,[],{orders:[issued('2026-12-01')]},now).ssl,'expired');
 assert.equal(siteHealth(site,[],{orders:[issued('2026-12-30')]},now).ssl,'expires-within-30d');
 assert.equal(siteHealth(site,[],null,now).ssl,'unknown');
 assert.equal(siteHealth(site,[],{orders:[]},now).ssl,'no-issued-record');
});
test('backup requires valid manifest and unexpired retention',()=>{
 assert.equal(siteHealth(site,[backup],null,now).backup,'ready');
 assert.equal(siteHealth(site,[{...backup,retentionUntilUtc:'2026-12-19'}],null,now).backup,'no-retained-ready');
 assert.equal(siteHealth(site,[{...backup,manifestSha256:'fake'}],null,now).backup,'no-retained-ready');
 assert.equal(siteHealth(site,[{...backup,createdUtc:'2026-12-01'}],null,now).backup,'older-than-7d');
 assert.equal(siteHealth(site,null,null,now).backup,'unknown');
});
test('page is bounded, failures independent and abort stops next batch',async()=>{
 const sites=Array.from({length:45},(_,i)=>({siteId:String(i)}));let active=0,max=0,calls=0;
 const read=async(id,k)=>{calls++;active++;max=Math.max(max,active);await new Promise(r=>setTimeout(r,1));active--;if(k==='ssl'&&id==='20')throw Error('denied');return k==='ssl'?{orders:[]}:[];};
 const r=await loadSitePage(sites,1,read,null,now);
 assert.equal(r.length,SITE_PAGE_SIZE);assert.equal(r[0].siteId,'20');assert.equal(r[0].ssl,'unknown');assert.equal(r[0].backup,'no-retained-ready');assert.equal(calls,40);assert(max<=4);
 const controller=new AbortController();let count=0;await loadSitePage(sites,0,async()=>{count++;controller.abort();return [];},controller.signal,now);assert.equal(count,4);
});
test('freshness and disk aggregation reject invalid values',()=>{
 assert.equal(isFresh(new Date(now-120000).toISOString(),now),true);assert.equal(isFresh(new Date(now-120001).toISOString(),now),false);assert.equal(isFresh(new Date(now+1).toISOString(),now),false);
 assert.equal(historyDiskUsed({disks:[{totalBytes:100,availableBytes:50},{totalBytes:900,availableBytes:900}]}),5);
 assert.equal(historyDiskUsed({disks:[{totalBytes:100,availableBytes:120}]}),null);
});

import {rateLabel,alertReasonLabel} from '../src/monitoring.js';
test('network rate is distinct from cumulative counter and alert reasons localized',()=>{assert.equal(rateLabel(125000),'1 Mbps');assert.equal(rateLabel(null),'—');assert.equal(rateLabel(-1),'—');assert.equal(alertReasonLabel('backup-overdue','en'),'Backup: overdue');});
