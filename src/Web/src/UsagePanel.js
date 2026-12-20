import {explain} from './feedback.js';
import {ref,watch} from 'vue';
export default {
 props:['tenant','token','subscriptions','lang'],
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
  function amount(bytes){
   if(!usage.value?.measuredUtc || bytes==null)return '—';
   return bytes<1048576 ? bytes+' B' : (bytes/1048576).toFixed(1)+' MB';
  }
  return {selected,usage,error,amount};
 },
 template:`<div><label>{{lang==='vi'?'Thống kê toàn gói đăng ký (gồm mọi website trong gói)':'Subscription totals across all websites'}}
 <select v-model="selected"><option value="">—</option><option v-for="s in subscriptions" :key="s.subscriptionId" :value="s.subscriptionId">{{s.displayName}} · {{s.planCode}} · {{s.serverId}}</option></select></label>
 <p v-if="!subscriptions.length">{{lang==='vi'?'Chưa có gói đăng ký':'No subscriptions'}}</p>
 <p v-if="error" role="alert">{{error}}</p>
 <div v-if="usage"><p>{{usage.planName}} · {{usage.websiteCount}} websites · {{usage.measuredUtc||'—'}}</p>
 <div v-for="[label,bytes,max] in [['Disk',usage.diskBytes,usage.diskQuotaMb],[lang==='vi'?'Lưu lượng tháng':'Monthly traffic',usage.bandwidthMonthBytes,usage.bandwidthQuotaMbMonth]]" :key="label">
 {{label}} · {{amount(bytes)}} / {{max}} MB
 <progress v-if="usage.measuredUtc&&max>0" :aria-label="label" :max="max" :value="bytes/1048576"></progress></div></div></div>`
};
