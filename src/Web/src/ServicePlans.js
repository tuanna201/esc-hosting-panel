import {computed,ref,watch} from 'vue';

const fields=[
 ['maxWebsites','Website','Websites',1,1000,1],
 ['maxDomainsPerSite','Tên miền / website','Domains / site',1,1000,10],
 ['maxDatabasesPerSite','Cơ sở dữ liệu / website','Databases / site',0,1000,5],
 ['maxBackupSetsPerSite','Bản sao lưu / website','Backups / site',0,1000,10],
 ['maxScheduledTasksPerSite','Tác vụ định kỳ / website','Scheduled tasks / site',0,1000,10],
 ['maxTransferAccountsPerSite','FTP/SFTP / website','FTP/SFTP / site',0,1000,2],
 ['diskQuotaMb','Dung lượng đĩa (MB)','Disk (MB)',128,10485760,10240],
 ['bandwidthQuotaMbMonth','Lưu lượng (MB/tháng)','Traffic (MB/month)',128,104857600,102400],
 ['databaseQuotaMb','Dung lượng DB (MB)','Database (MB)',64,1048576,1024],
 ['backupRetentionDays','Số ngày giữ bản sao','Backup retention (days)',1,365,7],
 ['cpuLimitPercent','CPU (%)','CPU (%)',0,100,25],
 ['privateMemoryMb','RAM (MB)','RAM (MB)',0,1048576,1024]
];
export function draftOf(source={},copy=false){
 const draft={planCode:copy?'':source.planCode??'',displayName:source.displayName??'',enabled:copy|| (source.enabled??true)};
 for(const [key,,, , ,initial] of fields)draft[key]=source[key]??initial;
 for(const key of ['allowPhp','allowAspnet','allowSsl'])draft[key]=source[key]??true;
 return draft;
}
export default {
 props:['lang','plans','busy','error','request'],emits:['clear','subscriptions'],
 setup(props,{emit}){
  const t=(vi,en)=>props.lang==='vi'?vi:en;
  const search=ref(''),status=ref('all'),size=ref(10),page=ref(1),asc=ref(true);
  const draft=ref(null),original=ref(null),tab=ref(0),message=ref(''),mainTab=ref('hosting'),selected=ref([]);
  const matches=computed(()=>props.plans.filter(p=>
   (status.value==='all'||p.enabled===(status.value==='on')) &&
   (p.displayName+' '+p.planCode).toLowerCase().includes(search.value.trim().toLowerCase()))
   .sort((a,b)=>(asc.value?1:-1)*a.displayName.localeCompare(b.displayName,props.lang,{numeric:true})));
  const pages=computed(()=>Math.max(1,Math.ceil(matches.value.length/size.value)));
  const rows=computed(()=>matches.value.slice((page.value-1)*size.value,page.value*size.value));
  watch([search,status,size],()=>page.value=1);
  watch(pages,n=>page.value=Math.min(page.value,n));
  watch(()=>props.plans,list=>selected.value=selected.value.filter(id=>list.some(p=>p.planId===id)));
  const allChosen=computed(()=>rows.value.length>0&&rows.value.every(p=>selected.value.includes(p.planId)));
  const chooseAll=on=>{selected.value=on?[...new Set([...selected.value,...rows.value.map(p=>p.planId)])]:selected.value.filter(id=>!rows.value.some(p=>p.planId===id));};
  const canCopy=computed(()=>selected.value.length===1);
  function copySelected(){const p=props.plans.find(x=>x.planId===selected.value[0]);if(canCopy.value&&p)open(p,true);}
  function pick(name){mainTab.value=name;emit('clear');message.value='';}
  function open(p={},copy=false){
   emit('clear');message.value='';tab.value=0;
   original.value=copy?null:p.planId?p:null;
   draft.value=draftOf(p,copy);
  }
  const invalid=computed(()=>fields.find(([key,,,min,max])=>{
   const n=draft.value[key];
   return !Number.isInteger(n)||n<min||n>max||(key==='privateMemoryMb'&&n>0&&n<128);
  }));
  async function save(){
   if(props.busy)return;
   if(invalid.value){tab.value=fields.indexOf(invalid.value)<10?0:2;return;}
   const data={...draft.value,displayName:draft.value.displayName.trim()};
   if(!data.displayName||(!data.enabled&&original.value?.activeSubscriptions))return;
   if(await props.request(data,original.value?.planId)){
    draft.value=null;search.value='';status.value='all';
    message.value=t('Đã lưu gói ','Saved plan ')+data.planCode;
   }
  }
  const amount=n=>n%1024===0?n/1024+' GB':n+' MB';
  return {mainTab,selected,allChosen,chooseAll,canCopy,copySelected,pick,t,fields,search,status,size,page,pages,asc,rows,matches,draft,original,tab,open,save,message,invalid,amount};
 },
 template:`<div class="service-plans plesk-tool-page">
 <p v-if="error" role="alert">{{error}}</p>
 <template v-if="!draft">
  <h2>{{t('Gói dịch vụ','Service plans')}}</h2>
  <div class="plesk-tabs" role="tablist">
   <button v-for="item in [['hosting',t('Gói dịch vụ lưu trữ','Hosting plans')],['reseller',t('Gói dịch vụ đại lý','Reseller plans')],['addons',t('Các dịch vụ bổ sung','Additional services')]]" :key="item[0]" type="button" role="tab" :aria-selected="mainTab===item[0]" :class="{active:mainTab===item[0]}" @click="pick(item[0])">{{item[1]}}</button>
  </div>
  <template v-if="mainTab==='hosting'">
   <p>{{t('Gói dịch vụ lưu trữ xác định hạn mức tài nguyên và quyền hạn của thuê bao. Chọn một gói để chỉnh sửa hoặc dùng làm mẫu cho gói mới.','Hosting plans define the resource limits and permissions of subscriptions. Pick a plan to edit it or use it as a template for a new one.')}}</p>
   <p role="status" v-if="message">{{message}}</p>
   <div class="plesk-toolbar">
    <button type="button" :disabled="busy" @click="open()">＋ {{t('Thêm gói dịch vụ','Add plan')}}</button>
    <button type="button" :disabled="busy||!canCopy" :title="canCopy?'':t('Chọn đúng một gói để sao chép.','Select exactly one plan to copy.')" @click="copySelected">{{t('Các gói bản sao','Copy plans')}}</button>
    <button type="button" disabled :title="t('Gói bổ sung chưa được hỗ trợ ở máy chủ.','Add-ons are not supported by the server yet.')">{{t('Thêm phần bổ sung','Add add-on')}}</button>
    <button type="button" disabled :title="t('Chưa có API xóa gói; hãy ngừng cấp gói để ẩn khỏi danh sách cấp mới.','There is no delete API; disable a plan to stop issuing it.')">{{t('Gỡ bỏ','Remove')}}</button>
    <button type="button" class="plan-light" :disabled="busy" @click="request()">{{t('Tải lại','Refresh')}}</button>
    <span class="plesk-search"><input type="search" v-model="search" :placeholder="t('Tìm tên hoặc mã gói','Search by name or code')" :aria-label="t('Tìm gói','Search plans')"></span>
    <select v-model="status" :aria-label="t('Trạng thái','Status')"><option value="all">{{t('Mọi trạng thái','All statuses')}}</option><option value="on">{{t('Đang cấp','Enabled')}}</option><option value="off">{{t('Ngừng cấp','Disabled')}}</option></select>
   </div>
   <div class="plesk-listbar"><span class="plesk-total">{{t('Tổng số','Total')}}: {{matches.length}}</span>
    <span>{{t('Mục trên mỗi trang','Entries per page')}}: <select v-model.number="size" :aria-label="t('Mỗi trang','Per page')"><option v-for="n in [10,25,100]" :key="n">{{n}}</option></select>
    <button type="button" class="linklike" :disabled="page<=1" @click="page--">‹ {{t('Trước','Previous')}}</button>{{page}} / {{pages}}
    <button type="button" class="linklike" :disabled="page>=pages" @click="page++">{{t('Sau','Next')}} ›</button></span>
   </div>
   <div class="table-wrap"><table><thead><tr>
    <th><input type="checkbox" :checked="allChosen" :disabled="!rows.length" :aria-label="t('Chọn tất cả','Select all')" @change="chooseAll($event.target.checked)"></th>
    <th><button class="plan-link" @click="asc=!asc">{{t('Tên gói dịch vụ','Plan name')}} {{asc?'↑':'↓'}}</button></th>
    <th>{{t('Lưu lượng','Traffic')}}</th><th>{{t('Dung lượng đĩa','Disk space')}}</th><th>{{t('Nhà cung cấp','Provider')}}</th>
    <th>{{t('Số lượng thuê bao','Subscriptions')}}</th><th>{{t('Trạng thái','Status')}}</th>
   </tr></thead><tbody><tr v-for="p in rows" :key="p.planId">
    <td><input type="checkbox" v-model="selected" :value="p.planId" :aria-label="t('Chọn ','Select ')+p.displayName"></td>
    <td><button class="plan-link" :disabled="busy" @click="open(p)">{{p.displayName}}</button><small> {{p.planCode}}</small></td>
    <td>{{amount(p.bandwidthQuotaMbMonth)}}/{{t('tháng','month')}}</td><td>{{amount(p.diskQuotaMb)}}</td><td>{{t('Quản trị viên','Administrator')}}</td>
    <td><button v-if="p.activeSubscriptions" type="button" class="plan-link" @click="$emit('subscriptions')">{{p.activeSubscriptions}}</button><span v-else>{{p.activeSubscriptions??'—'}}</span></td>
    <td>{{p.enabled?t('Đang cấp','Enabled'):t('Ngừng cấp','Disabled')}}</td>
   </tr><tr v-if="!rows.length"><td colspan="7">{{busy?t('Đang tải…','Loading…'):t('Không tìm thấy gói','No plans found')}}</td></tr></tbody></table></div>
  </template>
  <template v-else-if="mainTab==='reseller'">
   <p>{{t('Gói dịch vụ đại lý xác định tài nguyên và quyền hạn của tài khoản đại lý.','Reseller plans define the resources and permissions of reseller accounts.')}}</p>
   <p class="notice" role="note">{{t('Máy chủ chưa hỗ trợ gói dịch vụ đại lý nên các thao tác bên dưới tạm khóa. Tài khoản đại lý hiện được quản lý ở trang Đại lý.','The server does not support reseller plans yet, so the actions below are disabled. Reseller accounts are managed on the Resellers page.')}}</p>
   <div class="plesk-toolbar"><button type="button" disabled>＋ {{t('Thêm gói dịch vụ','Add plan')}}</button><button type="button" disabled>{{t('Các gói bản sao','Copy plans')}}</button><button type="button" disabled>{{t('Gỡ bỏ','Remove')}}</button></div>
   <div class="table-wrap"><table><thead><tr><th><input type="checkbox" disabled :aria-label="t('Chọn tất cả','Select all')"></th><th>{{t('Tên gói dịch vụ','Plan name')}}</th><th>{{t('Lưu lượng','Traffic')}}</th><th>{{t('Dung lượng đĩa','Disk space')}}</th><th>{{t('Số lượng đại lý','Resellers')}}</th></tr></thead>
    <tbody><tr><td colspan="5">{{t('Chưa có dữ liệu gói đại lý.','No reseller plan data available.')}}</td></tr></tbody></table></div>
  </template>
  <template v-else>
   <p>{{t('Dịch vụ bổ sung mở rộng gói dịch vụ lưu trữ bằng tài nguyên hoặc tính năng phụ.','Additional services extend hosting plans with extra resources or features.')}}</p>
   <p class="notice" role="note">{{t('Máy chủ chưa hỗ trợ dịch vụ bổ sung nên các thao tác bên dưới tạm khóa.','The server does not support additional services yet, so the actions below are disabled.')}}</p>
   <div class="plesk-toolbar"><button type="button" disabled>＋ {{t('Thêm dịch vụ','Add service')}}</button><button type="button" disabled>{{t('Làm cho có hiệu lực','Enable')}}</button><button type="button" disabled>{{t('Làm cho không có hiệu lực','Disable')}}</button><button type="button" disabled>{{t('Gỡ bỏ dịch vụ','Remove service')}}</button></div>
   <div class="table-wrap"><table><thead><tr><th><input type="checkbox" disabled :aria-label="t('Chọn tất cả','Select all')"></th><th>{{t('Tên dịch vụ và mô tả','Name and description')}}</th><th>{{t('Số lượng thuê bao','Subscriptions')}}</th></tr></thead>
    <tbody><tr><td colspan="3">{{t('Chưa có dữ liệu dịch vụ bổ sung.','No additional service data available.')}}</td></tr></tbody></table></div>
  </template>
 </template>
 <form v-else @submit.prevent="save">
  <h2>{{original?.displayName||t('Thêm gói dịch vụ','Add plan')}}</h2>
  <p v-if="original?.activeSubscriptions" class="notice">{{t('Thay đổi hạn mức sẽ ảnh hưởng đến các thuê bao đang hoạt động. Số thuê bao liên kết','Changes affect active subscriptions. Linked subscriptions')}} · {{original.activeSubscriptions}}</p>
  <div class="fields"><label>{{t('Tên gói','Plan name')}}<input required pattern=".*[^ ].*" maxlength="128" v-model="draft.displayName"></label>
   <label>{{t('Mã gói','Plan code')}}<input required maxlength="64" pattern="[a-zA-Z0-9._\\-]+" v-model="draft.planCode" placeholder="B100"></label></div>
  <div class="plan-bar plan-tabs"><button v-for="(name,i) in [t('Tài nguyên','Resources'),t('Quyền hạn','Permissions'),t('Hiệu suất','Performance')]" :key="i" type="button" :aria-pressed="tab===i" @click="tab=i">{{name}}</button></div>
  <div class="fields" v-if="tab!==1"><label v-for="f in (tab===0?fields.slice(0,10):fields.slice(10))" :key="f[0]">{{t(f[1],f[2])}}
   <input type="number" required :min="f[3]" :max="f[4]" v-model.number="draft[f[0]]"></label></div>
  <div v-else class="plan-bar"><label><input type="checkbox" v-model="draft.allowPhp"> PHP</label><label><input type="checkbox" v-model="draft.allowAspnet"> ASP.NET</label><label><input type="checkbox" v-model="draft.allowSsl"> SSL</label></div>
  <p v-if="invalid" role="alert">{{t(invalid[1],invalid[2])}} · {{invalid[0]==='privateMemoryMb'?t('0 hoặc 128–1048576','0 or 128–1048576'):invalid[3]+'–'+invalid[4]}}</p>
  <label v-if="original"><input type="checkbox" v-model="draft.enabled" :disabled="!!original.activeSubscriptions"> {{t('Cho phép cấp gói','Enable plan')}}</label>
  <div class="plan-bar"><button :disabled="busy||!draft.displayName.trim()">{{t('Lưu gói','Save plan')}}</button>
  <button type="button" class="plan-light" :disabled="busy" @click="draft=null;$emit('clear')">{{t('Hủy','Cancel')}}</button></div>
 </form></div>`
};
