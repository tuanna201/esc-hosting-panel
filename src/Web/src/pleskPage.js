// Pure helpers shared by the Plesk-style domain tool pages (FTP, databases). No network access.
export function crumbs(hostname,lang,current,noDomain){
 const vi=lang==='vi',domain=hostname||(vi?'Tên miền':'Domain');
 const last=current||(vi?'Website & Miền':'Websites & Domains');
 const home={label:vi?'Trang chủ':'Home',page:'home'};
 // Without a chosen domain the trail skips the subscription and domain steps.
 if(noDomain)return [home,{label:last,page:'websites'}];
 return [
  home,
  {label:vi?'Thuê bao':'Subscriptions',page:'subscriptions'},
  {label:domain,page:'websites'},
  {label:last,page:'websites'}
 ];
}
export function matches(text,query){
 const q=String(query||'').trim().toLowerCase();
 return !q||String(text||'').toLowerCase().includes(q);
}
export function pageOf(rows,size,page){
 const n=size==='all'||!(size>0)?rows.length||1:size,count=Math.max(1,Math.ceil(rows.length/n));
 const p=Math.min(Math.max(0,page),count-1);
 return {rows:rows.slice(p*n,p*n+n),page:p,pageCount:count};
}
