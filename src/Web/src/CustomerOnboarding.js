import {ref, onMounted, computed} from 'vue';
import {explain} from './feedback.js';

// Keep completed steps in memory so a failed request can be retried without
// creating a second account, subscription, or website.
export default {
 props:['token','lang'],
 emits:['created'],
 setup(props,{emit}) {
  const username=ref(''), password=ref(''), tenantId=ref(''), customerName=ref('');
  const planId=ref(''), hostname=ref(''), siteName=ref(''), serverId=ref('');
  const createWebsite=ref(true), plans=ref([]), servers=ref([]), busy=ref(false), error=ref(''), progress=ref('');
  const completed=ref({}), outcome=ref(null);
  const t=(vi,en)=>props.lang==='vi'?vi:en;
  const hosting=ref(true), temporary=ref(false), zone=ref(''), visible=ref(false);
  const domain=computed(()=> (temporary.value ? username.value.replace(/[^a-z0-9]+/g,'-').slice(0,50)+'-'+suffix+'.'+zone.value.trim() : hostname.value.trim()).toLowerCase());
  const suffix=crypto.getRandomValues(new Uint32Array(1))[0].toString(16);
  function generate(){
   const bytes=crypto.getRandomValues(new Uint8Array(20));
   password.value='Aa7!'+Array.from(bytes,b=>'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789_-!@#$%'[b%60]).join('');
   visible.value=true;
  }
  const headers=()=>({Authorization:'Bearer '+props.token,'Content-Type':'application/json'});
  async function request(path,method='GET',body=null,extra={}) {
   const response=await globalThis.fetch(path,{method,headers:{...headers(),...extra},body:body===null?undefined:JSON.stringify(body),cache:'no-store'});
   if(!response.ok){const data=await response.json().catch(()=>null);throw Error(data?.code||'HTTP '+response.status);}
   return response.status===204?null:response.json();
  }
  async function loadOptions(){
   try {const [p,s]=await Promise.all([request('/api/v1/admin/service-plans'),request('/api/v1/admin/servers')]);plans.value=p.filter(x=>x.enabled);if(plans.value.length===1)planId.value=plans.value[0].planId;servers.value=s.filter(x=>x.enabled&&x.certificateAssigned&&x.agentStatus==='online');if(!servers.value.some(x=>x.serverId===serverId.value))serverId.value=servers.value[0]?.serverId||'';}
   catch(e){error.value=explain(e,props.lang);}
  }
  onMounted(loadOptions);
  async function submit(){
   if(busy.value||outcome.value)return;
   if(!customerName.value.trim()){error.value=t('Nhập tên liên hệ','Enter a contact name');return;}
   busy.value=true;error.value='';
   const user=username.value.trim(), id=tenantId.value.trim()||user, host=domain.value;
   if(hosting.value && (!serverId.value || !planId.value || (createWebsite.value &&
     (host.length>253 || !host.includes('.') || !host.split('.').every(part=>/^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(part)) || !/[a-z]/.test(host.split('.').at(-1)))))){
    error.value=props.lang==='vi'?'Kiểm tra tên miền, gói và máy chủ trước khi tạo.':'Check domain, plan and server.';busy.value=false;return;
   }
   try {
    if(!completed.value.accountId){progress.value='Tạo tài khoản khách hàng';const a=await request('/api/v1/admin/accounts','POST',{username:user,password:password.value,role:'Customer'});completed.value.accountId=a.accountId;password.value='';visible.value=false;}
    if(!completed.value.tenant){progress.value='Tạo hồ sơ khách hàng';await request('/api/v1/admin/tenants','POST',{tenantId:id,displayName:customerName.value.trim()});completed.value.tenant=true;}
    if(!completed.value.member){progress.value='Cấp quyền cho khách hàng';await request('/api/v1/admin/tenants/'+encodeURIComponent(id)+'/members/'+encodeURIComponent(completed.value.accountId),'PUT',{assigned:true});completed.value.member=true;}
    if(hosting.value){
    if(!completed.value.subscriptionId){progress.value='Cấp gói hosting';const s=await request('/api/v1/admin/tenants/'+encodeURIComponent(id)+'/subscriptions','POST',{planId:planId.value,displayName:customerName.value.trim()+' Hosting',externalSource:null,externalServiceId:null,endsUtc:null});completed.value.subscriptionId=s.subscriptionId;}
    if(!completed.value.server){progress.value='Phân bổ máy chủ';await request('/api/v1/admin/tenants/'+encodeURIComponent(id)+'/servers/'+encodeURIComponent(serverId.value),'PUT',{assigned:true});completed.value.server=true;}
    if(createWebsite.value){
     if(!completed.value.siteId){progress.value='Đăng ký website và tên miền';const w=await request('/api/v1/tenants/'+encodeURIComponent(id)+'/websites','POST',{serverId:serverId.value,platform:'windows',name:siteName.value.trim()||host.replaceAll('.','-').slice(0,96),hostname:host,port:80,subscriptionId:completed.value.subscriptionId},{'Idempotency-Key':completed.value.websiteKey||=crypto.randomUUID()});completed.value.siteId=w.siteId;}
    }
    }
    outcome.value={tenantId:id,accountId:completed.value.accountId,siteId:completed.value.siteId||null};
    progress.value='';
    emit('created',outcome.value);
   }catch(e){error.value=(props.lang==='vi'?'Dừng ở bước “':'Stopped at “')+progress.value+'”: '+explain(e,props.lang);}
   finally{busy.value=false;}
  }
  return {t,hosting,temporary,zone,domain,visible,generate,username,password,tenantId,customerName,planId,hostname,siteName,serverId,createWebsite,plans,servers,busy,error,progress,completed,outcome,loadOptions,submit};
 },
 template:`<section class="onboarding">
 <h3>{{t('Thêm khách hàng mới','Add customer')}}</h3>
 <form v-if="!outcome" @submit.prevent="submit">
 <fieldset :disabled="busy"><legend>{{t('Thông tin liên hệ và truy cập','Contact and access')}}</legend>
 <div class="fields">
 <label>{{t('Tên liên hệ','Contact name')}} *<input v-model.trim="customerName" required maxlength="200" :disabled="!!completed.tenant"></label>
 <label>{{t('Tên đăng nhập','Username')}} *<input v-model.trim="username" required minlength="3" maxlength="64" pattern="[a-z0-9._\\-]+" autocomplete="off" :disabled="!!completed.accountId"></label>
 <label v-if="!completed.accountId">{{t('Mật khẩu','Password')}} *<input :type="visible?'text':'password'" v-model="password" minlength="12" required autocomplete="new-password"></label>
 <div v-if="!completed.accountId" class="actions"><button type="button" @click="generate">{{t('Khởi tạo','Generate')}}</button><button type="button" @click="visible=!visible">{{visible?t('Ẩn','Hide'):t('Hiện','Show')}}</button></div>
 </div>
 <details><summary>{{t('Mã khách hàng tùy chọn','Optional customer ID')}}</summary><input aria-label="Customer ID" v-model.trim="tenantId" :placeholder="username" maxlength="128" pattern="[A-Za-z0-9._\\-]+" :disabled="!!completed.tenant"></details>
 </fieldset>
 <fieldset :disabled="busy"><legend>{{t('Thuê bao','Subscription')}}</legend>
 <label><input type="checkbox" v-model="hosting" :disabled="!!completed.subscriptionId"> {{t('Tạo thuê bao cho khách hàng','Set up hosting')}}</label>
 <template v-if="hosting">
 <div class="fields"><label>{{t('Gói dịch vụ','Service plan')}} *
 <select v-model="planId" required :disabled="!!completed.subscriptionId"><option value="">—</option><option v-for="p in plans" :key="p.planId" :value="p.planId">{{p.displayName}} · {{p.planCode}}</option></select></label>
 <label>{{t('Máy chủ','Server')}} *<select v-model="serverId" required :disabled="!!completed.server"><option v-for="s in servers" :key="s.serverId" :value="s.serverId">{{s.serverId}}</option></select></label></div>
 <p v-if="!plans.length||!servers.length" class="notice">{{t('Cần gói hoạt động và Agent trực tuyến.','An enabled plan and online Agent are required.')}} <button type="button" @click="loadOptions">{{t('Tải lại','Reload')}}</button></p>
 <label><input type="checkbox" v-model="createWebsite" :disabled="!!completed.websiteKey"> {{t('Tạo website ngay','Create website now')}}</label>
 <template v-if="createWebsite"><h4>{{t('Chọn tên miền','Choose a domain')}}</h4>
 <div class="fields">
 <label><input type="radio" v-model="temporary" :value="false"> {{t('Tên miền đã đăng ký','Registered domain')}}</label>
 <label><input type="radio" v-model="temporary" :value="true"> {{t('Tên miền tạm thời','Temporary subdomain')}}</label>
 </div><div class="fields">
 <label v-if="temporary">{{t('Tên miền gốc bạn quản lý','Zone you manage')}} *<input required v-model.trim="zone" placeholder="demo.example.com"></label>
 <label v-else>{{t('Tên miền','Domain')}} *<input v-model.trim="hostname" required placeholder="example.com" maxlength="253"></label>
 <label>{{t('Tên website (tùy chọn)','Website name (optional)')}}<input v-model.trim="siteName" maxlength="96" :placeholder="domain.replaceAll('.','-').slice(0,96)"></label>
 </div><p v-if="temporary" class="notice">{{domain}} · {{t('Cần trỏ DNS về máy chủ. Panel không tự tạo DNS.','Point DNS to this server separately.')}}</p>
 </template></template></fieldset>
 <p v-if="error" role="alert">{{error}}</p>
 <button :disabled="busy||(hosting&&(!plans.length||!servers.length))">{{busy?progress:completed.accountId?t('Tiếp tục','Resume'):t('Thêm khách hàng','Add customer')}}</button>
 </form><p v-else class="notice" role="status">{{outcome.tenantId}} · {{outcome.siteId?t('Website đang chờ Agent tạo','Website queued')+' · '+domain:hosting?t('Đã cấp gói hosting','Hosting assigned'):t('Đã tạo khách hàng chưa có thuê bao','Customer created without hosting')}}</p></section>`
};
