import {usageAmount} from './usageAmount.js';
import {explain} from './feedback.js';
import {ref,watch} from 'vue';
export default {
 props:{tenant:String,token:String,subscriptions:Array,lang:String,detailed:Boolean},
 setup(props){
  const selected=ref(''),usage=ref(null),error=ref('');
  watch([()=>props.tenant,()=>props.subscriptions],([tenant,plans],previous)=>{
   if(tenant!==previous?.[0] || !plans.some(p=>p.subscriptionId===selected.value))
    selected.value=plans.length===1?plans[0].subscriptionId:'';
  },{immediate:true});
  watch([selected,()=>props.token,()=>props.tenant],async ([id,token,tenant],_,cleanup)=>{
   usage.value=null;error.value='';
   if(!id||!tenant||!token)return;
   const c=new AbortController(); cleanup(()=>c.abort());
   try{
    const r=await fetch('/api/v1/tenants/'+encodeURIComponent(tenant)+'/subscriptions/'+encodeURIComponent(id)+'/usage',{signal:c.signal,headers:{Authorization:'Bearer '+token},cache:'no-store'});
    if(!r.ok)throw Error('HTTP '+r.status);
    const data=await r.json();
    if(!c.signal.aborted)usage.value=data;
   }catch(e){if(!c.signal.aborted)error.value=explain(e,props.lang);}
  },{immediate:true});
  return {selected,usage,error,usageAmount};
 },
 template:`<div><label v-if="!detailed||subscriptions.length!==1">{{lang==='vi'?'Thống kê toàn gói đăng ký (gồm mọi website trong gói)':'Subscription totals across all websites'}}
 <select v-model="selected"><option value="">—</option><option v-for="s in subscriptions" :key="s.subscriptionId" :value="s.subscriptionId">{{s.displayName}} · {{s.planCode}} · {{s.serverId}}</option></select></label>
 <p v-if="!subscriptions.length">{{lang==='vi'?'Chưa có gói đăng ký':'No subscriptions'}}</p>
 <p v-if="error" role="alert">{{error}}</p>
 <div v-if="usage"><p>{{usage.planName}} · {{usage.websiteCount}} websites · {{usage.measuredUtc||'—'}}</p>
 <div v-if="detailed">
  <p>Website: {{usage.websiteCount}} / {{usage.maxWebsites}} · {{lang==='vi'?'Cơ sở dữ liệu':'Databases'}}: {{usage.databaseCount}} · {{lang==='vi'?'Bản sao lưu':'Backups'}}: {{usage.backupCount}}</p>
  <p>{{lang==='vi'?'Hạn mức':'Quota state'}}: {{usage.quotaState}} · {{lang==='vi'?'Máy chủ':'Server'}}: {{usage.serverId||'—'}}</p>
  <p>FSRM: {{usage.fsrmStatus||'—'}} · {{lang==='vi'?'Hạn mức cứng':'Hard limit'}}: {{usage.fsrmHardLimit?(lang==='vi'?'Có':'Yes'):(lang==='vi'?'Chưa xác nhận':'Unverified')}} · {{usage.fsrmConfiguredQuotaMb==null?'—':usage.fsrmConfiguredQuotaMb+' MB'}}</p>
  <p v-if="usage.fsrmReportedUtc">{{lang==='vi'?'Lần báo FSRM cuối':'Last FSRM report'}} · {{new Date(usage.fsrmReportedUtc).toLocaleString(lang==='vi'?'vi-VN':'en-US')}}</p>
  <p v-if="usage.diskExceeded||usage.bandwidthExceeded" class="notice" role="status">{{lang==='vi'?'Cấp phát mới đang bị khóa vì vượt hạn mức.':'New allocations are blocked because a quota was exceeded.'}}</p>
 </div>
 <div v-for="[label,bytes,max] in [['Disk',usage.diskBytes,usage.diskQuotaMb],[lang==='vi'?'Lưu lượng tháng':'Monthly traffic',usage.bandwidthMonthBytes,usage.bandwidthQuotaMbMonth]]" :key="label">
 {{label}} · {{usageAmount(bytes,usage.measuredUtc)}} / {{max}} MB
 <progress v-if="usage.measuredUtc&&max>0" :aria-label="label" :max="max" :value="bytes/1048576"></progress></div></div></div>`
};
