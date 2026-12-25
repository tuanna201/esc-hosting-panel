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
  const checked=ref([]), statusMenu=ref(false), statusPlan=ref(null), statusBusy=ref(false), statusResults=ref([]), dnsDismissed=ref(false);
  const removeBusy=ref(false), removeResults=ref([]), dnsChecks=ref({});
  const dialog=ref(null), mode=ref(''), tenantId=ref(''), assigned=ref(true);
  const customers=ref([]), tenants=ref([]), hostname=ref('');
  const primaryDomain=ref(''), primaryTemp=ref(false), primarySetup=ref(false), childSaving=ref(false);
  const t=(vi,en)=>props.lang==='vi'?vi:en;
  const controller=new AbortController();
  onUnmounted(()=>controller.abort());
  const selectedRows=computed(()=>rows.value.filter(row=>checked.value.includes(row.domainId)));
  const selected=computed(()=>selectedRows.value.length===1&&!selectedRows.value[0].removed?selectedRows.value[0]:null);
  const allChecked=computed(()=>rows.value.length>0&&rows.value.every(row=>checked.value.includes(row.domainId)));
  const dnsRows=computed(()=>rows.value.filter(row=>!row.removed&&row.kind!=='primary'));
  const hasSelection=computed(()=>selectedRows.value.length>0);
  // Only reserved aliases/subdomains can be removed one by one; a primary domain is the website itself.
  const removable=computed(()=>selectedRows.value.filter(row=>!row.removed&&row.kind!=='primary'));
  const removeBlocked=computed(()=>selectedRows.value.length-removable.value.length);
  const canRemove=computed(()=>removable.value.length>0&&removeBlocked.value===0);
  const removeHint=computed(()=>!hasSelection.value?t('Chọn ít nhất một tên miền phụ hoặc bí danh','Select at least one subdomain or alias'):
   removeBlocked.value?t('Tên miền chính chỉ gỡ cùng website: dùng Gỡ bỏ ở trang Thuê bao','A primary domain goes away with its website: use Remove on the Subscriptions page'):
   t('Gỡ các tên miền phụ/bí danh đã chọn','Remove the selected subdomains/aliases'));
  // Read-only: resolves the hostname from the panel server and compares with the configured hosting addresses.
  async function checkDns(row){
   const key=row.hostname;
   if(dnsChecks.value[key]?.busy)return;
   dnsChecks.value={...dnsChecks.value,[key]:{busy:true}};
   try{
    const response=await fetch('/api/v1/admin/dns-check?host='+encodeURIComponent(key),{headers:{Authorization:'Bearer '+props.token},cache:'no-store',signal:controller.signal});
    if(!response.ok)throw new Error('HTTP '+response.status);
    const body=await response.json();
    dnsChecks.value={...dnsChecks.value,[key]:{busy:false,status:body.status,addresses:body.addresses||[],expected:body.expected||[]}};
   }catch(e){
    if(e?.name!=='AbortError')dnsChecks.value={...dnsChecks.value,[key]:{busy:false,status:'error'}};
   }
  }
  const dnsText=row=>{
   const c=dnsChecks.value[row.hostname];
   if(!c||c.busy)return '';
   const ips=(c.addresses||[]).join(', ');
   return c.status==='match'?t('DNS đúng: ','DNS OK: ')+ips:
    c.status==='mismatch'?t('DNS trỏ sai: ','DNS points elsewhere: ')+ips+' ('+t('cần ','expected ')+(c.expected||[]).join(', ')+')':
    c.status==='resolved-unchecked'?t('Phân giải được: ','Resolves to: ')+ips+t(' (chưa cấu hình IP máy chủ để so sánh)',' (no server IPs configured to compare)'):
    c.status==='unresolved'?t('Chưa phân giải được tên miền','Hostname does not resolve'):t('Không kiểm tra được DNS','DNS check failed');
  };
  function openRemove(){
   if(!canRemove.value)return;
   removeResults.value=[];error.value='';message.value='';
   dialog.value.showModal();mode.value='remove';
  }
  async function applyRemove(){
   if(!canRemove.value||removeBusy.value)return;
   removeBusy.value=true;removeResults.value=[];
   for(const row of removable.value){
    try{
     const response=await fetch('/api/v1/tenants/'+encodeURIComponent(row.tenantId)+'/websites/'+encodeURIComponent(row.siteId)+'/domains/'+encodeURIComponent(row.domainId),{
      method:'DELETE',signal:controller.signal,cache:'no-store',headers:{Authorization:'Bearer '+props.token}
     });
     if(!response.ok)throw Error('HTTP '+response.status);
     removeResults.value.push({domainId:row.domainId,hostname:row.hostname,ok:true});
    }catch(e){
     if(controller.signal.aborted)return;
     removeResults.value.push({domainId:row.domainId,hostname:row.hostname,ok:false,code:explain(e,props.lang)});
    }
   }
   removeBusy.value=false;
   if(removeResults.value.some(r=>r.ok))message.value=t('Đã gỡ ','Removed ')+removeResults.value.filter(r=>r.ok).length+t(' tên miền.',' domain(s).');
   await load();
  }
  function toggleAll(on){checked.value=on?rows.value.map(row=>row.domainId):[];}
  function openStatus(next){
   statusMenu.value=false;statusResults.value=[];error.value='';
   const sites=new Map();
   for(const row of selectedRows.value)if(!row.removed&&!sites.has(row.siteId))sites.set(row.siteId,row);
   statusPlan.value={next,sites:[...sites.values()]};
   dialog.value.showModal();mode.value='status';
  }
  async function applyStatus(){
   const plan=statusPlan.value;
   if(!plan||statusBusy.value)return;
   statusBusy.value=true;statusResults.value=[];
   const kind=plan.next==='active'?'start':'stop';
   for(const row of plan.sites){
    try{
     await fetch('/api/v1/tenants/'+encodeURIComponent(row.tenantId)+'/websites/'+encodeURIComponent(row.siteId)+'/operations',{
      method:'POST',signal:controller.signal,cache:'no-store',
      headers:{Authorization:'Bearer '+props.token,'Content-Type':'application/json','Idempotency-Key':crypto.randomUUID()},
      body:JSON.stringify({kind})
     }).then(response=>{if(!response.ok)throw Error('HTTP '+response.status);});
     statusResults.value.push({siteId:row.siteId,hostname:row.hostname,ok:true});
    }catch(e){
     if(controller.signal.aborted)return;
     statusResults.value.push({siteId:row.siteId,hostname:row.hostname,ok:false,code:explain(e,props.lang)});
    }
   }
   statusBusy.value=false;
  }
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
   checked.value=[];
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
   if(saving.value||childSaving.value||statusBusy.value||removeBusy.value)return;
   statusPlan.value=null;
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
   dnsChecks,checkDns,dnsText,owners,owner,selected,selectedRows,allChecked,dnsRows,hasSelection,checked,statusMenu,statusPlan,statusBusy,statusResults,dnsDismissed,removeBusy,removeResults,removable,canRemove,removeHint,openRemove,applyRemove,toggleAll,openStatus,applyStatus,hostname,primaryDomain,primaryTemp,primarySetup,childSaving,t,pageCount,bytes,domainStatus,load,move,addPrimary,reserve,close,save,onCreated};
 },
 template:`<section class="customer-page admin-domain-page">
 <div class="customer-heading"><div><h2>{{t('Tên miền','Domains')}}</h2><p>{{t('Quản lý tên miền theo website và khách hàng.','Manage domains by website and customer.')}}</p></div></div>
 <div class="actions">
  <button type="button" @click="addPrimary">+ {{t('Thêm miền','Add domain')}}</button>
  <button type="button" class="language" :disabled="!selected" @click="reserve('subdomain')">{{t('Thêm tên miền phụ','Add subdomain')}}</button>
  <button type="button" class="language" :disabled="!selected" @click="reserve('alias')">{{t('Thêm bí danh','Add domain alias')}}</button>
  <span class="status-menu" style="position:relative;display:inline-block">
   <button type="button" class="language" data-action="set-status" aria-haspopup="menu" :aria-expanded="statusMenu" :disabled="!hasSelection" :title="hasSelection?t('Dừng hoặc chạy lại website của các tên miền đã chọn','Stop or start the websites of the selected domains'):t('Chọn ít nhất một tên miền','Select at least one domain')" @click="statusMenu=!statusMenu">{{t('Đặt trạng thái','Set status')}}<span aria-hidden="true"> ▾</span></button>
   <ul v-if="statusMenu" role="menu" class="status-menu-list" style="position:absolute;z-index:5;margin:0;padding:4px 0;list-style:none;background:#fff;border:1px solid #ccc">
    <li role="none"><button type="button" role="menuitem" class="language" data-status="suspended" @click="openStatus('suspended')">{{t('Đã đình chỉ','Suspended')}}</button></li>
    <li role="none"><button type="button" role="menuitem" class="language" data-status="active" @click="openStatus('active')">{{t('Hoạt động','Active')}}</button></li>
   </ul></span>
  <button type="button" class="language" data-action="remove" :disabled="!canRemove" :title="removeHint" @click="openRemove">{{t('Gỡ bỏ','Remove')}}</button>
 </div>
 <div v-if="dnsRows.length&&!dnsDismissed" class="notice" role="status" data-role="dns-warning">
  <strong>{{t('DNS cần chú ý','DNS needs attention')}}</strong> · {{dnsRows.length}} {{t('tên miền phụ hoặc bí danh mới được giữ chỗ trên trang này; cần tạo bản ghi DNS và binding IIS thủ công.','subdomains or aliases on this page are reserved only; DNS records and the IIS binding must be set up manually.')}}
  <button type="button" class="language" @click="dnsDismissed=true">{{t('Bỏ qua','Dismiss')}}</button>
 </div>
 <form class="customer-list-toolbar" @submit.prevent="load(true)">
  <label>{{t('Tìm tên miền hoặc khách hàng','Search domains or customers')}}<input v-model="search" type="search" maxlength="253"></label>
  <button type="submit" class="language" :disabled="loading">{{t('Tìm','Search')}}</button>
 </form>
 <p v-if="message" class="notice" role="status">{{message}}</p>
 <p v-if="error && !mode" role="alert">{{error}}</p>
 <p v-if="loading" role="status">{{t('Đang tải…','Loading…')}}</p>
 <div v-if="rows.length" class="table-wrap customer-table"><table>
  <thead><tr><th><input type="checkbox" :checked="allChecked" :aria-label="t('Chọn tất cả','Select all')" @change="toggleAll($event.target.checked)"></th><th>{{t('Tên miền','Domain')}}</th><th>{{t('Khách hàng','Customer')}}</th><th>{{t('Sử dụng đĩa','Disk use')}}</th><th>{{t('Lưu lượng tháng','Monthly traffic')}}</th><th>{{t('Trạng thái','Status')}}</th><th>{{t('Quản lý','Manage')}}</th></tr></thead>
  <tbody><tr v-for="row in rows" :key="row.domainId">
   <td><input type="checkbox" v-model="checked" :value="row.domainId" :disabled="row.removed" :aria-label="row.hostname"></td>
   <td><strong>{{row.hostname}}</strong><br><small>{{row.kind==='primary'?t('Tên miền chính','Primary'):row.kind==='alias'?t('Bí danh','Alias'):t('Tên miền phụ','Subdomain')}}</small></td>
   <td>{{row.customerName}}<br><small>{{row.tenantId}}</small></td><td>{{bytes(row.diskBytes)}}</td><td>{{bytes(row.bandwidthBytes)}}</td>
   <td>{{domainStatus(row)}}<br v-if="!row.removed&&row.kind!=='primary'"><small v-if="!row.removed&&row.kind!=='primary'" data-role="dns-row" :title="t('Cần cấu hình DNS và binding IIS','DNS and IIS binding need configuration')">⚠ {{t('DNS cần chú ý','DNS needs attention')}}</small><template v-if="!row.removed"><br><button type="button" class="linklike" data-action="dns-check" :disabled="dnsChecks[row.hostname]?.busy" @click="checkDns(row)">{{t('Kiểm tra DNS','Check DNS')}}</button> <small v-if="dnsText(row)" data-role="dns-result" :data-status="dnsChecks[row.hostname]?.status">{{dnsText(row)}}</small></template></td>
   <td><div class="actions"><button type="button" class="language" @click="$emit('manage',row,'websites')">{{t('Website','Website')}}</button>
   <button type="button" class="language" :disabled="row.removed" @click="$emit('manage',row,'files')">{{t('Tệp','Files')}}</button>
   <button type="button" class="language" :disabled="row.removed" @click="$emit('manage',row,'transfer')">FTP</button>
   <button type="button" class="language" :disabled="row.removed" @click="$emit('manage',row,'databases')">{{t('CSDL','Databases')}}</button></div></td>
  </tr></tbody>
 </table></div>
 <p v-else-if="!loading&&!error">{{t('Chưa có tên miền phù hợp.','No matching domains.')}}</p>
 <div class="domain-pagination">
  <span>{{total}} {{t('tên miền','domains')}} · {{t('Trang','Page')}} {{page+1}}/{{pageCount}}</span>
  <label>{{t('Mỗi trang','Per page')}}<select v-model.number="size" :disabled="loading" @change="load(true)"><option :value="10">10</option><option :value="25">25</option><option :value="100">100</option></select></label>
  <button type="button" class="language" :disabled="loading||page===0" @click="move(-1)">{{t('Trước','Previous')}}</button>
  <button type="button" class="language" :disabled="loading||page+1>=pageCount" @click="move(1)">{{t('Sau','Next')}}</button>
 </div>
 <dialog ref="dialog" class="domain-dialog" aria-labelledby="domain-dialog-title" @cancel.prevent="close">
  <header><h2 id="domain-dialog-title">{{mode==='remove'?t('Gỡ bỏ tên miền','Remove domains'):mode==='status'?t('Đặt trạng thái tên miền','Set domain status'):mode==='alias'?t('Thêm bí danh tên miền','Add domain alias'):mode==='subdomain'?t('Thêm tên miền phụ','Add subdomain'):t('Thêm miền mới','Add a domain')}}</h2><button type="button" class="language" :disabled="saving||childSaving" @click="close" :aria-label="t('Đóng','Close')">×</button></header>
  <p v-if="error" role="alert">{{error}}</p>
  <template v-if="mode==='remove'">
   <p>{{t('Gỡ các tên miền phụ/bí danh sau khỏi website của chúng. Website, tệp và tên miền chính không bị ảnh hưởng.','Remove these subdomains/aliases from their websites. The website, its files and its primary domain are not affected.')}}</p>
   <p class="notice">{{t('Các tên miền này chỉ được giữ chỗ trong bảng quản lý, chưa có binding IIS nên không cần dọn IIS. Hành động được ghi nhật ký kiểm toán.','These names were only reserved in the catalog and have no IIS binding, so no IIS cleanup is needed. The action is audited.')}}</p>
   <ul><li v-for="row in removable" :key="row.domainId"><strong>{{row.hostname}}</strong> · {{row.customerName}}</li></ul>
   <ul v-if="removeResults.length" data-role="remove-results"><li v-for="r in removeResults" :key="r.domainId">{{r.hostname}}: {{r.ok?t('Đã gỡ','Removed'):r.code}}</li></ul>
   <div class="actions"><button type="button" data-action="confirm-remove" :disabled="removeBusy||!canRemove||removeResults.length>0" @click="applyRemove">{{t('Xác nhận gỡ bỏ','Confirm removal')}}</button><button type="button" class="language" :disabled="removeBusy" @click="close">{{t('Đóng','Close')}}</button></div>
  </template>
  <template v-else-if="mode==='status'&&statusPlan">
   <p>{{statusPlan.next==='suspended'?t('Dừng website của các tên miền sau (xếp hàng tác vụ IIS). Khách truy cập sẽ không vào được cho tới khi chạy lại.','Stop the websites of these domains (IIS jobs are queued). Visitors lose access until started again.'):t('Chạy lại website của các tên miền sau (xếp hàng tác vụ IIS).','Start the websites of these domains (IIS jobs are queued).')}}</p>
   <p class="notice">{{t('Trạng thái áp dụng cho cả website, nên tên miền phụ và bí danh đi theo website của chúng.','Status applies to the whole website, so subdomains and aliases follow their website.')}}</p>
   <ul><li v-for="row in statusPlan.sites" :key="row.siteId"><strong>{{row.hostname}}</strong> · {{row.customerName}}</li></ul>
   <ul v-if="statusResults.length" data-role="status-results"><li v-for="r in statusResults" :key="r.siteId">{{r.hostname}}: {{r.ok?t('Đã xếp hàng','Queued'):r.code}}</li></ul>
   <div class="actions"><button type="button" :disabled="statusBusy||!statusPlan.sites.length||statusResults.length===statusPlan.sites.length" @click="applyStatus">{{t('Đồng ý','Confirm')}}</button><button type="button" class="language" :disabled="statusBusy" @click="close">{{t('Đóng','Close')}}</button></div>
  </template>
  <template v-else-if="mode==='primary'">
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
    <label>{{assigned?t('Chọn khách hàng','Select a customer'):t('Chọn khách hàng quản trị','Select an administrative customer')}}
     <select v-model="tenantId" :disabled="saving"><option value="">—</option><option v-for="item in owners" :key="item.tenantId" :value="item.tenantId">{{item.customerName||item.username}} · {{item.tenantId}}</option></select>
    </label>
    <div class="actions">
     <button type="button" :disabled="saving||!owner||!primaryDomain" @click="primarySetup=true">{{t('Tiếp tục','Continue')}}</button>
     <button v-if="assigned" type="button" class="language" :disabled="saving" @click="close();$emit('new-customer',{domain:primaryDomain,temporary:primaryTemp})">{{t('Tạo khách hàng mới cùng hosting','Create a customer with hosting')}}</button>
    </div>
   </template>
   <CustomerWorkspace v-else :key="owner.tenantId" :customer="owner" :token="token" :lang="lang" :initial-domain="primaryDomain" :initial-temporary="primaryTemp" domain-only @busy="childSaving=$event" @back="primarySetup=false" @created="onCreated"/>
  </template>
  <form v-else-if="mode==='alias'||mode==='subdomain'" @submit.prevent="save">
   <p>{{t('Website đã chọn','Selected website')}} · {{selected?.hostname}}</p>
   <label>{{t('Tên miền đầy đủ','Full domain name')}}<input v-model.trim="hostname" required maxlength="253" placeholder="demo.example.com" :disabled="saving"></label>
   <p class="notice">{{t('Thao tác này giữ chỗ tên miền. DNS và binding IIS cần cấu hình riêng.','This reserves the name. DNS and IIS binding are configured separately.')}}</p>
   <div class="actions"><button :disabled="saving">{{t('Lưu tên miền','Reserve domain')}}</button><button type="button" class="language" :disabled="saving" @click="close">{{t('Quay lại','Back')}}</button></div>
  </form>
 </dialog>
 </section>`
};
