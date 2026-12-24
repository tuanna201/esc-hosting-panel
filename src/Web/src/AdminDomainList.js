import { computed, onMounted, onUnmounted, ref } from 'vue';
import { explain, stateLabel } from './feedback.js';
import CustomerWorkspace from './CustomerWorkspace.js';

export default {
 components: { CustomerWorkspace },
 props: ['token', 'lang'],
 emits: ['manage', 'new-customer'],
 setup(props) {
  const rows=ref([]), total=ref(0), page=ref(0), size=ref(25), search=ref(''), appliedSearch=ref('');
  const loading=ref(false), saving=ref(false), error=ref(''), message=ref('');
  const dialog=ref(null), mode=ref(''), tenantId=ref(''), assigned=ref(true);
  const customers=ref([]), tenants=ref([]), selected=ref(null), hostname=ref('');
  const primaryDomain=ref(''), primaryTemp=ref(false), primarySetup=ref(false), childSaving=ref(false);
  const t=(vi,en)=>props.lang==='vi'?vi:en;
  const controller=new AbortController();
  onUnmounted(()=>controller.abort());
  const owners=computed(()=>assigned.value?customers.value:tenants.value);
  const owner=computed(()=>owners.value.find(row=>row.tenantId===tenantId.value));
  const pageCount=computed(()=>Math.max(1,Math.ceil(total.value/size.value)));
  const bytes=value=>value == null?'—':new Intl.NumberFormat(t('vi-VN','en-US'),{ maximumFractionDigits:1 }).format(value/1048576)+' MB';
  const domainStatus=row=>row.removed?t('Đã gỡ website','Website removed'):
   row.kind!=='primary'?t('Chờ cấu hình IIS','Pending IIS binding'):
   row.jobState==='succeeded'?t('Đã tạo trên IIS','Provisioned in IIS'):stateLabel(row.jobState,props.lang);

  async function request(url, body) {
   const response=await fetch(url,{
    method:body?'POST':'GET', signal:controller.signal, cache:'no-store',
    headers:{Authorization:'Bearer '+props.token,'Content-Type':'application/json'},
    body:body?JSON.stringify(body):undefined
   });
   if(!response.ok){
    const details=await response.json().catch(()=>null);
    throw Error(details?.code||'HTTP '+response.status);
   }
   return response.json();
  }
  async function load(reset=false) {
   if(loading.value)return;
   if(reset){page.value=0;appliedSearch.value=search.value.trim();}
   loading.value=true;error.value='';
   try{
    const params=new URLSearchParams({q:appliedSearch.value,offset:String(page.value*size.value),size:String(size.value)});
    const result=await request('/api/v1/admin/domains?'+params);
    total.value=result.total;
    rows.value=result.items;
   }catch(e){if(!controller.signal.aborted)error.value=explain(e,props.lang);}
   finally{loading.value=false;}
  }
  function move(step){page.value+=step;load();}
  onMounted(load);
  async function addPrimary(){
   mode.value='primary';tenantId.value='';error.value='';message.value='';
   primaryDomain.value='';primaryTemp.value=false;primarySetup.value=false;
   dialog.value.showModal();
   saving.value=true;
   try {
    const records=await request('/api/v1/admin/customers');
    const byTenant=new Map();
    for(const row of records)if(row.tenantId&&!byTenant.has(row.tenantId))byTenant.set(row.tenantId,row);
    customers.value=[...byTenant.values()];
    tenants.value=(await request('/api/v1/admin/tenants')).map(row=>({
     tenantId:row.tenantId,customerName:row.displayName,createdUtc:row.createdUtc
    }));
   }catch(e){if(!controller.signal.aborted)error.value=explain(e,props.lang);}
   finally{saving.value=false;}
  }
  function reserve(kind){
   if(!selected.value)return;
   mode.value=kind;hostname.value='';error.value='';message.value='';
   dialog.value.showModal();
  }
  function close(){
   if(saving.value||childSaving.value)return;
   dialog.value.close();
   mode.value='';
   error.value='';
  }
  async function save(){
   const row=selected.value;
   if(saving.value||!row||!['alias','subdomain'].includes(mode.value))return;
   saving.value=true;error.value='';
   let reserved=false;
   try{
    await request('/api/v1/tenants/'+encodeURIComponent(row.tenantId)+'/websites/'+encodeURIComponent(row.siteId)+'/domains',
     {hostname:hostname.value.trim().toLowerCase(),kind:mode.value});
    reserved=true;
   }catch(e){if(!controller.signal.aborted)error.value=explain(e,props.lang);}
   finally{saving.value=false;}
   if(reserved){
    close();message.value=t('Đã giữ chỗ tên miền. Cần cấu hình DNS và binding IIS.','Domain reserved. DNS and IIS binding still require configuration.');
    search.value=hostname.value.trim();await load(true);
   }
  }
  function onCreated(host){
   childSaving.value=false;
   close();
   message.value=t('Đã xếp hàng tạo website cho ','Website creation queued for ')+host;
   search.value=host;
   load(true);
  }
  return {rows,total,page,size,search,loading,saving,error,message,dialog,mode,tenantId,assigned,
   owners,owner,selected,hostname,primaryDomain,primaryTemp,primarySetup,childSaving,t,pageCount,bytes,domainStatus,load,move,addPrimary,reserve,close,save,onCreated};
 },
 template:`<section class="customer-page admin-domain-page">
 <div class="customer-heading"><div><h2>{{t('Tên miền','Domains')}}</h2><p>{{t('Quản lý tên miền theo website và khách hàng.','Manage domains by website and customer.')}}</p></div></div>
 <div class="actions">
  <button type="button" @click="addPrimary">+ {{t('Thêm miền','Add domain')}}</button>
  <button type="button" class="language" :disabled="!selected" @click="reserve('subdomain')">{{t('Thêm tên miền phụ','Add subdomain')}}</button>
  <button type="button" class="language" :disabled="!selected" @click="reserve('alias')">{{t('Thêm bí danh','Add domain alias')}}</button>
 </div>
 <form class="customer-list-toolbar" @submit.prevent="selected=null;load(true)">
  <label>{{t('Tìm tên miền hoặc khách hàng','Search domains or customers')}}<input v-model="search" type="search" maxlength="253"></label>
  <button type="submit" class="language" :disabled="loading">{{t('Tìm','Search')}}</button>
 </form>
 <p v-if="message" class="notice" role="status">{{message}}</p>
 <p v-if="error && !mode" role="alert">{{error}}</p>
 <p v-if="loading" role="status">{{t('Đang tải…','Loading…')}}</p>
 <div v-if="rows.length" class="table-wrap customer-table"><table>
  <thead><tr><th>{{t('Chọn website','Select website')}}</th><th>{{t('Tên miền','Domain')}}</th><th>{{t('Khách hàng','Customer')}}</th><th>{{t('Sử dụng đĩa','Disk use')}}</th><th>{{t('Lưu lượng tháng','Monthly traffic')}}</th><th>{{t('Trạng thái','Status')}}</th><th>{{t('Quản lý','Manage')}}</th></tr></thead>
  <tbody><tr v-for="row in rows" :key="row.domainId">
   <td><input type="radio" name="domain-site" :disabled="row.removed" :checked="selected?.domainId===row.domainId" :aria-label="row.hostname" @change="selected=row"></td>
   <td><strong>{{row.hostname}}</strong><br><small>{{row.kind==='primary'?t('Tên miền chính','Primary'):row.kind==='alias'?t('Bí danh','Alias'):t('Tên miền phụ','Subdomain')}}</small></td>
   <td>{{row.customerName}}<br><small>{{row.tenantId}}</small></td><td>{{bytes(row.diskBytes)}}</td><td>{{bytes(row.bandwidthBytes)}}</td>
   <td>{{domainStatus(row)}}</td>
   <td><div class="actions"><button type="button" class="language" @click="$emit('manage',row,'websites')">{{t('Website','Website')}}</button>
   <button type="button" class="language" :disabled="row.removed" @click="$emit('manage',row,'files')">{{t('Tệp','Files')}}</button>
   <button type="button" class="language" :disabled="row.removed" @click="$emit('manage',row,'transfer')">FTPS / SFTP</button>
   <button type="button" class="language" :disabled="row.removed" @click="$emit('manage',row,'databases')">{{t('CSDL','Databases')}}</button></div></td>
  </tr></tbody>
 </table></div>
 <p v-else-if="!loading&&!error">{{t('Chưa có tên miền phù hợp.','No matching domains.')}}</p>
 <div class="domain-pagination">
  <span>{{total}} {{t('tên miền','domains')}} · {{t('Trang','Page')}} {{page+1}}/{{pageCount}}</span>
  <label>{{t('Mỗi trang','Per page')}}<select v-model.number="size" :disabled="loading" @change="selected=null;load(true)"><option :value="10">10</option><option :value="25">25</option><option :value="100">100</option></select></label>
  <button type="button" class="language" :disabled="loading||page===0" @click="selected=null;move(-1)">{{t('Trước','Previous')}}</button>
  <button type="button" class="language" :disabled="loading||page+1>=pageCount" @click="selected=null;move(1)">{{t('Sau','Next')}}</button>
 </div>
 <dialog ref="dialog" class="domain-dialog" aria-labelledby="domain-dialog-title" @cancel.prevent="close">
  <header><h2 id="domain-dialog-title">{{mode==='alias'?t('Thêm bí danh tên miền','Add domain alias'):mode==='subdomain'?t('Thêm tên miền phụ','Add subdomain'):t('Thêm miền mới','Add a domain')}}</h2><button type="button" class="language" :disabled="saving||childSaving" @click="close" :aria-label="t('Đóng','Close')">×</button></header>
  <p v-if="error" role="alert">{{error}}</p>
  <template v-if="mode==='primary'">
   <template v-if="!primarySetup">
    <fieldset class="onboarding">
     <legend>{{t('Chọn loại tên miền','Choose your domain type')}}</legend>
     <div class="domain-options">
      <label class="domain-option"><input type="radio" v-model="primaryTemp" :value="false"><span><strong>{{t('Tên miền đã đăng ký','Registered domain')}}</strong></span></label>
      <label class="domain-option"><input type="radio" v-model="primaryTemp" :value="true"><span><strong>{{t('Tên miền tạm thời','Temporary domain')}}</strong></span></label>
     </div>
     <label>{{primaryTemp?t('Tên miền gốc bạn quản lý','Base domain you manage'):t('Tên miền đã đăng ký','Registered domain')}}<input v-model.trim="primaryDomain" maxlength="253" placeholder="example.com"></label>
    </fieldset>
    <label><input type="checkbox" v-model="assigned" :disabled="saving" @change="tenantId=''">{{t('Gán miền này cho khách hàng','Assign domain to a customer')}}</label>
    <label>{{assigned?t('Chọn khách hàng','Select a customer'):t('Chọn tenant quản trị','Select an administrative tenant')}}
     <select v-model="tenantId" :disabled="saving"><option value="">—</option><option v-for="item in owners" :key="item.tenantId" :value="item.tenantId">{{item.customerName||item.username}} · {{item.tenantId}}</option></select>
    </label>
    <div class="actions">
     <button type="button" :disabled="saving||!owner||!primaryDomain" @click="primarySetup=true">{{t('Tiếp tục','Continue')}}</button>
     <button v-if="assigned" type="button" class="language" :disabled="saving" @click="close();$emit('new-customer',{domain:primaryDomain,temporary:primaryTemp})">{{t('Tạo khách hàng mới cùng hosting','Create a customer with hosting')}}</button>
    </div>
   </template>
   <CustomerWorkspace v-else :key="owner.tenantId" :customer="owner" :token="token" :lang="lang" :initial-domain="primaryDomain" :initial-temporary="primaryTemp" domain-only @busy="childSaving=$event" @back="primarySetup=false" @created="onCreated"/>
  </template>
  <form v-else @submit.prevent="save">
   <p>{{t('Website đã chọn','Selected website')}} · {{selected?.hostname}}</p>
   <label>{{t('Tên miền đầy đủ','Full domain name')}}<input v-model.trim="hostname" required maxlength="253" placeholder="demo.example.com" :disabled="saving"></label>
   <p class="notice">{{t('Thao tác này giữ chỗ tên miền. DNS và binding IIS cần cấu hình riêng.','This reserves the name. DNS and IIS binding are configured separately.')}}</p>
   <div class="actions"><button :disabled="saving">{{t('Lưu tên miền','Reserve domain')}}</button><button type="button" class="language" :disabled="saving" @click="close">{{t('Quay lại','Back')}}</button></div>
  </form>
 </dialog>
 </section>`
};
