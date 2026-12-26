import {ref, onMounted, computed} from 'vue';
import {explain} from './feedback.js';
import ContactFields from './ContactFields.js';
import {contactPayload,emptyContact,validateContact} from './contactProfile.js';

// Keep completed steps in memory so a failed request can be retried without
// creating a second account, subscription, or website.
export default {
 components:{ContactFields},
 props:{token:String,lang:String,initialDomain:String,initialTemporary:Boolean},
 emits:['created'],
 setup(props,{emit}) {
  const username=ref(''), password=ref(''), tenantId=ref(''), customerName=ref('');
  const planId=ref(''), hostname=ref(props.initialTemporary?'':props.initialDomain||''), siteName=ref(''), serverId=ref('');
  const createWebsite=ref(true), plans=ref([]), servers=ref([]), busy=ref(false), error=ref(''), progress=ref('');
  const completed=ref({}), outcome=ref(null), contact=ref(emptyContact()), contactErrors=ref({});
  const t=(vi,en)=>props.lang==='vi'?vi:en;
  const hosting=ref(true), temporary=ref(!!props.initialTemporary), zone=ref(props.initialTemporary?props.initialDomain||'':''), visible=ref(false);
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
   try {
    const availablePlans=await request('/api/v1/admin/service-plans');
    const fleet=await request('/api/v1/admin/servers/fleet');
    plans.value=availablePlans.filter(plan=>plan.enabled);
    if(plans.value.length===1)planId.value=plans.value[0].planId;
    servers.value=fleet.filter(server=>{
     if(server.policy)return server.health?.eligible===true;
     // The queue supports explicit placement on legacy servers without a policy.
     const receivedAt=Date.parse(server.receivedUtc);
     return server.enabled&&server.certificateAssigned&&Number.isFinite(receivedAt)&&Date.now()-receivedAt<=120_000;
    });
    if(!completed.value.server&&!servers.value.some(server=>server.serverId===serverId.value))
     serverId.value=servers.value[0]?.serverId||'';
   }
   catch(e){error.value=explain(e,props.lang);}
  }
  onMounted(loadOptions);
  async function submit(){
   if(busy.value||outcome.value)return;
   if(!customerName.value.trim()){error.value=t('Nhập tên khách hàng','Enter a customer name');return;}
   contactErrors.value=completed.value.contact?{}:validateContact(contact.value);
   if(Object.keys(contactErrors.value).length){error.value=t('Kiểm tra thông tin liên hệ.','Check the contact information.');return;}
   busy.value=true;error.value='';
   const user=username.value.trim(), id=tenantId.value.trim()||user, host=domain.value;
   if(hosting.value && (!serverId.value || !planId.value || (createWebsite.value &&
     (host.length>253 || !host.includes('.') || !host.split('.').every(part=>/^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(part)) || !/[a-z]/.test(host.split('.').at(-1)))))){
    error.value=props.lang==='vi'?'Kiểm tra tên miền, gói và máy chủ trước khi tạo.':'Check domain, plan and server.';busy.value=false;return;
   }
   try {
    if(!completed.value.accountId){progress.value='Tạo tài khoản khách hàng';const a=await request('/api/v1/admin/accounts','POST',{username:user,password:password.value,role:'Customer'});completed.value.accountId=a.accountId;password.value='';visible.value=false;}
    if(!completed.value.tenant){progress.value='Tạo hồ sơ khách hàng';await request('/api/v1/admin/tenants','POST',{tenantId:id,displayName:customerName.value.trim()});completed.value.tenant=true;}
    if(!completed.value.contact){progress.value='Lưu thông tin liên hệ';await request('/api/v1/admin/accounts/'+encodeURIComponent(completed.value.accountId)+'/contact','PUT',contactPayload(contact.value));completed.value.contact=true;}
    if(!completed.value.member){progress.value='Cấp quyền cho khách hàng';await request('/api/v1/admin/tenants/'+encodeURIComponent(id)+'/members/'+encodeURIComponent(completed.value.accountId),'PUT',{assigned:true});completed.value.member=true;}
    if(hosting.value){
    if(!completed.value.subscriptionId){progress.value='Cấp gói hosting';const s=await request('/api/v1/admin/tenants/'+encodeURIComponent(id)+'/subscriptions','POST',{planId:planId.value,displayName:customerName.value.trim()+' Hosting',externalSource:null,externalServiceId:null,endsUtc:null});completed.value.subscriptionId=s.subscriptionId;}
    if(!completed.value.server){progress.value='Phân bổ máy chủ';await request('/api/v1/admin/tenants/'+encodeURIComponent(id)+'/servers/'+encodeURIComponent(serverId.value),'PUT',{assigned:true});completed.value.server=true;}
    if(createWebsite.value){
     if(!completed.value.siteId){progress.value='Đăng ký website và tên miền';const w=await request('/api/v1/tenants/'+encodeURIComponent(id)+'/websites','POST',{serverId:serverId.value,platform:'windows',name:siteName.value.trim()||host.replaceAll('.','-').slice(0,63),hostname:host,port:80,subscriptionId:completed.value.subscriptionId},{'Idempotency-Key':completed.value.websiteKey||=crypto.randomUUID()});completed.value.siteId=w.siteId;}
    }
    }
    outcome.value={tenantId:id,accountId:completed.value.accountId,siteId:completed.value.siteId||null};
    progress.value='';
    emit('created',outcome.value);
   }catch(e){error.value=(props.lang==='vi'?'Dừng ở bước “':'Stopped at “')+progress.value+'”: '+explain(e,props.lang);}
   finally{busy.value=false;}
  }
  return {contact,contactErrors,t,hosting,temporary,zone,domain,visible,generate,username,password,tenantId,customerName,planId,hostname,siteName,serverId,createWebsite,plans,servers,busy,error,progress,completed,outcome,loadOptions,submit};
 },
 template:`<section class="onboarding onboarding-simple">
 <h3>{{t('Tạo host mới','Create hosting')}}</h3>
 <p class="onboarding-intro">{{t('Tạo tài khoản khách hàng, cấp gói và tạo website trong một lần.','Create a customer login, assign a plan and set up the website in one flow.')}}</p>
 <form v-if="!outcome" @submit.prevent="submit">
 <section class="onboarding-step" :aria-disabled="busy">
  <h4><span class="step-number">1</span>{{t('Tài khoản khách hàng','Customer account')}}</h4>
  <div class="fields">
   <label>{{t('Tên khách hàng','Customer name')}} *<input v-model.trim="customerName" required maxlength="200" :disabled="busy||!!completed.tenant"></label>
   <label>{{t('Tên đăng nhập','Username')}} *<input v-model.trim="username" required minlength="3" maxlength="64" pattern="[a-z0-9._\\-]+" autocomplete="off" :disabled="busy||!!completed.accountId"></label>
  </div>
  <contact-fields v-model="contact" :lang="lang" :errors="contactErrors" :disabled="busy||!!completed.contact"/>
  <div v-if="!completed.accountId" class="password-row">
   <label>{{t('Mật khẩu','Password')}} *<input :type="visible?'text':'password'" v-model="password" minlength="12" required autocomplete="new-password"></label>
   <button type="button" class="secondary-button" @click="generate">{{t('Tạo mật khẩu','Generate password')}}</button>
   <button type="button" class="text-button" @click="visible=!visible">{{visible?t('Ẩn','Hide'):t('Hiện','Show')}}</button>
  </div>
  <details class="optional-details"><summary>{{t('Thông tin nâng cao','Advanced options')}}</summary>
   <label>{{t('Mã khách hàng tùy chọn','Optional customer ID')}}<input v-model.trim="tenantId" :placeholder="username" maxlength="128" pattern="[A-Za-z0-9._\\-]+" :disabled="busy||!!completed.tenant"></label>
  </details>
 </section>
 <section class="onboarding-step" :aria-disabled="busy">
  <h4><span class="step-number">2</span>{{t('Gói hosting và tên miền','Hosting plan and domain')}}</h4>
  <label class="toggle-row"><input type="checkbox" v-model="hosting" :disabled="busy||!!completed.subscriptionId"><span><strong>{{t('Tạo hosting và website ngay','Set up hosting and website now')}}</strong><small>{{t('Bỏ chọn nếu chỉ muốn tạo tài khoản khách hàng.','Turn off to create only the customer login.')}}</small></span></label>
  <template v-if="hosting">
   <label>{{t('Gói dịch vụ','Service plan')}} *
    <select v-model="planId" required :disabled="busy||!!completed.subscriptionId"><option value="">— {{t('Chọn gói','Choose a plan')}} —</option><option v-for="p in plans" :key="p.planId" :value="p.planId">{{p.displayName}} · {{p.planCode}}</option></select>
   </label>
   <p v-if="!plans.length||!servers.length" class="notice">{{t('Cần có gói đang bật và máy chủ đủ điều kiện tạo hosting.','An enabled plan and a server eligible for hosting are required.')}} <button type="button" @click="loadOptions">{{t('Tải lại','Reload')}}</button></p>
   <div class="domain-picker">
    <h5>{{t('Tên miền của bạn','Your domain')}}</h5>
    <div class="domain-options">
     <label class="domain-option"><input type="radio" v-model="temporary" :value="false" :disabled="busy||!!completed.websiteKey"><span><strong>{{t('Đã có tên miền','I have a domain')}}</strong><small>{{t('Tên miền bạn đã đăng ký','A domain you already registered')}}</small></span></label>
     <label class="domain-option"><input type="radio" v-model="temporary" :value="true" :disabled="busy||!!completed.websiteKey"><span><strong>{{t('Dùng tên miền tạm','Use a temporary domain')}}</strong><small>{{t('Tạo subdomain để thử hoặc cấu hình DNS sau','Create a subdomain and configure DNS later')}}</small></span></label>
    </div>
    <label v-if="temporary">{{t('Tên miền gốc bạn quản lý','Domain you manage')}} *<input required v-model.trim="zone" placeholder="example.com" :disabled="busy||!!completed.websiteKey"></label>
    <label v-else>{{t('Tên miền đã đăng ký','Registered domain')}} *<input v-model.trim="hostname" required placeholder="example.com" maxlength="253" :disabled="busy||!!completed.websiteKey"></label>
    <p v-if="temporary&&zone" class="domain-preview"><strong>{{t('Tên host sẽ tạo','Host name')}}:</strong> {{domain}}<br><small>{{t('Bạn cần trỏ DNS về máy chủ trước khi website truy cập được.','Point DNS to the server before the site can be reached.')}}</small></p>
   </div>
   <details class="optional-details">
    <summary>{{t('Tùy chọn máy chủ và website','Server and website options')}}</summary>
    <label v-if="servers.length>1">{{t('Máy chủ','Server')}} *
     <select v-model="serverId" required :disabled="busy||!!completed.server"><option v-for="s in servers" :key="s.serverId" :value="s.serverId">{{s.serverId}}</option></select>
    </label>
    <label>{{t('Tên website','Website name')}}<input v-model.trim="siteName" maxlength="63" :placeholder="domain.replaceAll('.','-').slice(0,63)" :disabled="busy||!!completed.websiteKey"></label>
   </details>
  </template>
 </section>
 <p v-if="error" role="alert">{{error}}</p>
 <div class="onboarding-actions"><button class="primary-button" :disabled="busy||(hosting&&(!plans.length||!servers.length))">{{busy?progress:completed.accountId?t('Tiếp tục tạo host','Continue setup'):t('Tạo host','Create hosting')}}</button></div>
 </form>
 <p v-else class="notice success-notice" role="status">{{outcome.tenantId}} · {{outcome.siteId?t('Website đã được xếp hàng tạo','Website creation queued')+' · '+domain:hosting?t('Đã cấp gói hosting','Hosting plan assigned'):t('Đã tạo tài khoản khách hàng','Customer account created')}}</p>
 </section>`
};
