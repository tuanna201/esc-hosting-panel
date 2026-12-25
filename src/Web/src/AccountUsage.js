import {ref,watch} from 'vue';
import {explain} from './feedback.js';
import {usageAmount} from './usageAmount.js';
// Customer account page: used vs plan limit per subscription (read-only; tenant scoped by the API).
export function limitRows(u,lang){
 const vi=lang==='vi',mb=1048576;
 return [
  {key:'websites',label:vi?'Website':'Websites',used:u.websiteCount,limit:u.maxWebsites},
  {key:'disk',label:vi?'Dung lượng đĩa (MB)':'Disk space (MB)',used:Math.round(u.diskBytes/mb),limit:u.diskQuotaMb,measured:!!u.measuredUtc},
  {key:'traffic',label:vi?'Lưu lượng tháng (MB)':'Monthly traffic (MB)',used:Math.round(u.bandwidthMonthBytes/mb),limit:u.bandwidthQuotaMbMonth,measured:!!u.measuredUtc},
  {key:'databases',label:vi?'Cơ sở dữ liệu (tối đa mỗi website)':'Databases (max per website)',used:u.databaseCount,limit:u.maxDatabasesPerSite*u.maxWebsites,perSite:u.maxDatabasesPerSite},
  {key:'backups',label:vi?'Bản sao lưu (tối đa mỗi website)':'Backups (max per website)',used:u.backupCount,limit:u.maxBackupSetsPerSite*u.maxWebsites,perSite:u.maxBackupSetsPerSite}
 ].filter(r=>Number.isFinite(r.limit));
}
export default {
 props:{tenant:String,token:String,lang:String},
 setup(props){
  const rows=ref([]),error=ref(''),busy=ref(false);
  watch([()=>props.tenant,()=>props.token],async([tenant,token],_,cleanup)=>{
   rows.value=[];error.value='';
   if(!tenant||!token)return;
   const c=new AbortController();cleanup(()=>c.abort());
   const base='/api/v1/tenants/'+encodeURIComponent(tenant),opt={signal:c.signal,headers:{Authorization:'Bearer '+token},cache:'no-store'};
   busy.value=true;
   try{
    const r=await fetch(base+'/subscriptions',opt);if(!r.ok)throw Error('HTTP '+r.status);
    const subs=(await r.json()).filter(s=>s.status==='active').slice(0,20);
    const out=[];
    for(const s of subs){
     const u=await fetch(base+'/subscriptions/'+encodeURIComponent(s.subscriptionId)+'/usage',opt);
     if(u.ok)out.push({sub:s,usage:await u.json()});
    }
    if(!c.signal.aborted)rows.value=out;
   }catch(e){if(!c.signal.aborted)error.value=explain(e,props.lang);}
   finally{if(!c.signal.aborted)busy.value=false;}
  },{immediate:true});
  return {rows,error,busy,limitRows,usageAmount};
 },
 template:`<section class="account-usage" data-section="usage"><h3>{{lang==='vi'?'Gói dịch vụ và mức sử dụng':'Plan and usage'}}</h3>
 <p v-if="busy" class="notice">{{lang==='vi'?'Đang tải…':'Loading…'}}</p><p v-if="error" role="alert">{{error}}</p>
 <p v-if="!busy&&!error&&!rows.length" class="notice">{{lang==='vi'?'Chưa có gói dịch vụ đang hoạt động.':'No active plan.'}}</p>
 <article v-for="r in rows" :key="r.sub.subscriptionId"><h4>{{r.sub.displayName}} · {{r.usage.planName}}</h4>
 <p v-if="r.usage.diskExceeded||r.usage.bandwidthExceeded" class="notice" role="status">{{lang==='vi'?'Đã chạm hạn mức: cấp phát mới bị khóa.':'Quota reached: new allocations are blocked.'}}</p>
 <div class="table-wrap"><table><thead><tr><th>{{lang==='vi'?'Tài nguyên':'Resource'}}</th><th>{{lang==='vi'?'Đã dùng':'Used'}}</th><th>{{lang==='vi'?'Giới hạn':'Limit'}}</th><th></th></tr></thead><tbody>
 <tr v-for="x in limitRows(r.usage,lang)" :key="x.key" :data-resource="x.key"><td>{{x.label}}</td><td>{{x.measured===false?'—':x.used}}</td><td>{{x.limit}}</td><td><progress v-if="x.measured!==false&&x.limit>0" :aria-label="x.label" :max="x.limit" :value="Math.min(x.used,x.limit)"></progress></td></tr></tbody></table></div></article></section>`
};
