import {ref, onMounted} from 'vue';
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
  const headers=()=>({Authorization:'Bearer '+props.token,'Content-Type':'application/json'});
  async function request(path,method='GET',body=null,extra={}) {
   const response=await globalThis.fetch(path,{method,headers:{...headers(),...extra},body:body===null?undefined:JSON.stringify(body),cache:'no-store'});
   if(!response.ok){const data=await response.json().catch(()=>null);throw Error(data?.code||'HTTP '+response.status);}
   return response.status===204?null:response.json();
  }
  async function loadOptions(){
   try {const [p,s]=await Promise.all([request('/api/v1/admin/service-plans'),request('/api/v1/admin/servers')]);plans.value=p.filter(x=>x.enabled);servers.value=s.filter(x=>x.enabled&&x.certificateAssigned&&x.agentStatus==='online');if(!servers.value.some(x=>x.serverId===serverId.value))serverId.value=servers.value[0]?.serverId||'';}
   catch(e){error.value=explain(e,props.lang);}
  }
  onMounted(loadOptions);
  async function submit(){
   if(busy.value||outcome.value)return;
   busy.value=true;error.value='';
   const id=tenantId.value.trim(), user=username.value.trim(), host=hostname.value.trim().toLowerCase();
   try {
    if(!completed.value.accountId){progress.value='Tạo tài khoản khách hàng';const a=await request('/api/v1/admin/accounts','POST',{username:user,password:password.value,role:'Customer'});completed.value.accountId=a.accountId;password.value='';}
    if(!completed.value.tenant){progress.value='Tạo hồ sơ khách hàng';await request('/api/v1/admin/tenants','POST',{tenantId:id,displayName:customerName.value.trim()});completed.value.tenant=true;}
    if(!completed.value.member){progress.value='Cấp quyền cho khách hàng';await request('/api/v1/admin/tenants/'+encodeURIComponent(id)+'/members/'+encodeURIComponent(completed.value.accountId),'PUT',{assigned:true});completed.value.member=true;}
    if(!completed.value.subscriptionId){progress.value='Cấp gói hosting';const s=await request('/api/v1/admin/tenants/'+encodeURIComponent(id)+'/subscriptions','POST',{planId:planId.value,displayName:customerName.value.trim()+' Hosting',externalSource:null,externalServiceId:null,endsUtc:null});completed.value.subscriptionId=s.subscriptionId;}
    if(!completed.value.server){progress.value='Phân bổ máy chủ';await request('/api/v1/admin/tenants/'+encodeURIComponent(id)+'/servers/'+encodeURIComponent(serverId.value),'PUT',{assigned:true});completed.value.server=true;}
    if(createWebsite.value){
     if(!completed.value.siteId){progress.value='Đăng ký website và tên miền';const w=await request('/api/v1/tenants/'+encodeURIComponent(id)+'/websites','POST',{serverId:serverId.value,platform:'windows',name:siteName.value.trim(),hostname:host,port:80,subscriptionId:completed.value.subscriptionId},{'Idempotency-Key':completed.value.websiteKey||=crypto.randomUUID()});completed.value.siteId=w.siteId;}
    }
    outcome.value={tenantId:id,accountId:completed.value.accountId,siteId:completed.value.siteId||null};
    progress.value='Hoàn tất đăng ký. Website đang chờ Agent tạo trên IIS.';
    emit('created',outcome.value);
   }catch(e){error.value=(props.lang==='vi'?'Dừng ở bước “':'Stopped at “')+progress.value+'”: '+explain(e,props.lang);}
   finally{busy.value=false;}
  }
  return {username,password,tenantId,customerName,planId,hostname,siteName,serverId,createWebsite,plans,servers,busy,error,progress,completed,outcome,loadOptions,submit};
 },
 template:`<section class="onboarding"><h3>{{lang==='vi'?'Thêm khách hàng và cấp hosting':'Add customer and hosting'}}</h3>
 <p class="notice">{{lang==='vi'?'Tạo tài khoản, gói hosting và website trong một lần. Khách hàng sau đó có thể tự thêm website và database trong hạn mức gói.':'Create the account, hosting subscription and website together. The customer can then add websites and databases within the plan limits.'}}</p>
 <form v-if="!outcome" @submit.prevent="submit"><div class="fields">
 <label>{{lang==='vi'?'Tên khách hàng':'Customer name'}}<input v-model="customerName" maxlength="200" required :disabled="!!completed.tenant"></label>
 <label>{{lang==='vi'?'Mã khách hàng':'Customer ID'}}<input v-model="tenantId" maxlength="128" pattern="[A-Za-z0-9._-]+" required :disabled="!!completed.tenant"></label>
 <label>{{lang==='vi'?'Tên đăng nhập':'Username'}}<input v-model="username" minlength="3" maxlength="64" pattern="[a-z0-9._-]+" required :disabled="!!completed.accountId"></label>
 <label v-if="!completed.accountId">{{lang==='vi'?'Mật khẩu đăng nhập':'Password'}}<input type="password" v-model="password" autocomplete="new-password" minlength="12" required></label>
 <label>{{lang==='vi'?'Gói hosting':'Hosting plan'}}<select v-model="planId" required :disabled="!!completed.subscriptionId"><option value="">—</option><option v-for="p in plans" :key="p.planId" :value="p.planId">{{p.displayName}} · {{p.planCode}}</option></select></label>
 <div><span>{{lang==='vi'?'Máy chủ tự chọn':'Selected server'}}: <strong>{{serverId||'—'}}</strong></span><details v-if="servers.length>1 && !completed.server"><summary>{{lang==='vi'?'Chọn máy chủ khác':'Choose another server'}}</summary><select v-model="serverId"><option v-for="s in servers" :key="s.serverId" :value="s.serverId">{{s.serverId}}</option></select></details></div></div><label><input type="checkbox" v-model="createWebsite" :disabled="!!completed.siteId">{{lang==='vi'?'Tạo website cho khách ngay':'Create a website now'}}</label>
 <div v-if="createWebsite" class="fields"><label>{{lang==='vi'?'Tên miền đã đăng ký':'Existing domain'}}<input v-model="hostname" placeholder="example.com" maxlength="253" required :disabled="!!completed.siteId"></label><label>{{lang==='vi'?'Tên website':'Website name'}}<input v-model="siteName" maxlength="96" required :disabled="!!completed.siteId"></label></div>
 <p v-if="!plans.length||!servers.length" class="notice">{{lang==='vi'?'Cần gói hosting và máy chủ Windows có Agent đang kết nối.':'An enabled hosting plan and connected Windows Agent are required.'}} <button type="button" @click="loadOptions">{{lang==='vi'?'Tải lại':'Reload'}}</button></p>
 <button :disabled="busy||!plans.length||!servers.length">{{busy?progress:(lang==='vi'?'Thêm khách hàng':'Add customer')}}</button>
 <p v-if="error" role="alert">{{error}} {{lang==='vi'?'Sửa thông tin rồi bấm lại để tiếp tục từ bước này.':'Correct the details and retry from this step.'}}</p></form>
 <p v-else class="notice" role="status">{{lang==='vi'?'Đã cấp tài khoản và gói cho':'Account and plan created for'}} <strong>{{outcome.tenantId}}</strong>. {{outcome.siteId?(lang==='vi'?'Website đang chờ Agent tạo.':'Website provisioning is queued.'):(lang==='vi'?'Khách hàng có thể đăng nhập.':'The customer can sign in.')}}</p></section>`
};
