// Pure helpers: no write actions and no cross-tenant reads.
export const SITE_PAGE_SIZE=20;
export function isFresh(received,now=Date.now()){
 const age=now-Date.parse(received);return Number.isFinite(age)&&age>=0&&age<=120000;
}
export function siteHealth(site,backups,ssl,now=Date.now()){
 const out={siteId:site.siteId,name:site.hostname||site.siteName||site.siteId,backup:'unknown',ssl:'unknown',backupDate:null,certificates:0};
 if(Array.isArray(backups)){
  const ready=backups.filter(b=>b?.state==='ready'&&typeof b.manifestSha256==='string'&&/^[a-f0-9]{64}$/i.test(b.manifestSha256)&&Number.isFinite(Date.parse(b.createdUtc))&&Date.parse(b.createdUtc)<=now&&Date.parse(b.retentionUntilUtc)>now).sort((a,b)=>Date.parse(b.createdUtc)-Date.parse(a.createdUtc))[0];
  out.backupDate=ready?.createdUtc??null;
  out.backup=ready?(now-Date.parse(ready.createdUtc)>7*86400000?'older-than-7d':'ready'):'no-retained-ready';
 }
 if(ssl&&Array.isArray(ssl.orders)){
  const latest=new Map();
  for(const order of ssl.orders){
   if(order?.state!=='issued'||!order.hostname||!Number.isFinite(Date.parse(order.notAfterUtc)))continue;
   const key=order.hostname.toLowerCase();
   if(!latest.has(key)||Date.parse(order.notAfterUtc)>Date.parse(latest.get(key).notAfterUtc))latest.set(key,order);
  }
  out.certificates=latest.size;
  const expires=[...latest.values()].map(o=>Date.parse(o.notAfterUtc));
  out.ssl=!expires.length?'no-issued-record':expires.some(t=>t<=now)?'expired':expires.some(t=>t-now<=30*86400000)?'expires-within-30d':'issued-record';
 }
 return out;
}
export async function loadSitePage(sites,page,read,signal,now=Date.now()){
 const rows=sites.slice(page*SITE_PAGE_SIZE,(page+1)*SITE_PAGE_SIZE);
 const results=[];
 for(let i=0;i<rows.length;i+=2){
  if(signal?.aborted)break;
  const batch=await Promise.all(rows.slice(i,i+2).map(async site=>{
   const [backup,ssl]=await Promise.allSettled([read(site.siteId,'backups'),read(site.siteId,'ssl')]);
   return siteHealth(site,backup.status==='fulfilled'?backup.value:null,ssl.status==='fulfilled'?ssl.value:null,now);
  }));
  results.push(...batch);
 }
 return results;
}
export function bytesLabel(value){
 if(!Number.isFinite(value)||value<0)return '—';
 return (value/1048576).toLocaleString(undefined,{maximumFractionDigits:1})+' MiB';
}
export function historyDiskUsed(host){
 const disks=host?.disks;
 if(!Array.isArray(disks)||!disks.length||disks.some(d=>!Number.isFinite(d.totalBytes)||!Number.isFinite(d.availableBytes)||d.totalBytes<=0||d.availableBytes<0||d.availableBytes>d.totalBytes))return null;
 return Math.round(100*(1-disks.reduce((a,d)=>a+d.availableBytes,0)/disks.reduce((a,d)=>a+d.totalBytes,0)));
}

export function healthLabel(state,lang){
 const labels={
 'unknown':['Không rõ / lỗi đọc','Unknown / read failure'],
 'no-retained-ready':['Chưa có backup ready còn hạn','No retained ready backup'],
 'older-than-7d':['Backup hơn 7 ngày','Backup older than 7 days'],
 'ready':['Ready · có manifest','Ready · manifest recorded'],
 'no-issued-record':['Chưa ghi nhận SSL đã cấp','No issued SSL recorded'],
 'expired':['Đã hết hạn','Expired'],
 'expires-within-30d':['Hết hạn trong 30 ngày','Expires within 30 days'],
 'issued-record':['SSL đã ghi nhận','Issued SSL recorded']
 };
 return labels[state]?.[lang==='vi'?0:1]??state;
}

export function rateLabel(bytes){
 if(!Number.isFinite(bytes)||bytes<0)return '—';
 return (8*bytes/1000000).toLocaleString(undefined,{maximumFractionDigits:2})+' Mbps';
}
export function alertReasonLabel(code,lang){
 const labels={'ssl-expiry-record':['SSL: gần/hết hạn theo bản ghi','SSL: recorded expiry'],'backup-failed':['Backup: lỗi gần nhất','Backup: latest failure'],'backup-overdue':['Backup: quá lịch','Backup: overdue'],'subscription-quota':['Gói: cảnh báo quota','Subscription: quota flag'],'plan-disk-warning':['Gói: đến ngưỡng cảnh báo Disk','Plan: disk warning threshold'],'plan-bandwidth-warning':['Gói: đến ngưỡng cảnh báo băng thông','Plan: bandwidth warning threshold'],'plan-usage-unknown':['Gói: thiếu số liệu quota mới','Plan: incomplete current usage']};
 return labels[code]?.[lang==='vi'?0:1]??code;
}
