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
 props:['lang','plans','busy','error','request'],emits:['clear'],
 setup(props,{emit}){
  const t=(vi,en)=>props.lang==='vi'?vi:en;
  const search=ref(''),status=ref('all'),size=ref(10),page=ref(1),asc=ref(true);
  const draft=ref(null),original=ref(null),tab=ref(0),message=ref('');
  const matches=computed(()=>props.plans.filter(p=>
   (status.value==='all'||p.enabled===(status.value==='on')) &&
   (p.displayName+' '+p.planCode).toLowerCase().includes(search.value.trim().toLowerCase()))
   .sort((a,b)=>(asc.value?1:-1)*a.displayName.localeCompare(b.displayName,props.lang,{numeric:true})));
  const pages=computed(()=>Math.max(1,Math.ceil(matches.value.length/size.value)));
  const rows=computed(()=>matches.value.slice((page.value-1)*size.value,page.value*size.value));
  watch([search,status,size],()=>page.value=1);
  watch(pages,n=>page.value=Math.min(page.value,n));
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
  return {t,fields,search,status,size,page,pages,asc,rows,matches,draft,original,tab,open,save,message,invalid,amount};
 },
 template:`<div class="service-plans">
 <p v-if="error" role="alert">{{error}}</p>
 <template v-if="!draft">
  <h2>{{t('Gói dịch vụ lưu trữ','Hosting plans')}}</h2>
  <p role="status" v-if="message">{{message}}</p>
  <div class="plan-bar">
   <button :disabled="busy" @click="open()">+ {{t('Thêm gói dịch vụ','Add plan')}}</button>
   <button class="plan-light" :disabled="busy" @click="request()">{{t('Tải lại','Refresh')}}</button>
   <input type="search" v-model="search" :placeholder="t('Tìm tên hoặc mã gói','Search by name or code')" :aria-label="t('Tìm gói','Search plans')">
   <select v-model="status" :aria-label="t('Trạng thái','Status')"><option value="all">{{t('Mọi trạng thái','All statuses')}}</option><option value="on">{{t('Đang cấp','Enabled')}}</option><option value="off">{{t('Ngừng cấp','Disabled')}}</option></select>
  </div>
  <div class="plan-bar"><span>{{matches.length}} {{t('gói','plans')}}</span>
   <label>{{t('Mỗi trang','Per page')}} <select v-model.number="size"><option v-for="n in [10,25,100]" :key="n">{{n}}</option></select></label>
   <button class="plan-light" :disabled="page<=1" @click="page--">{{t('Trước','Previous')}}</button>{{page}} / {{pages}}
   <button class="plan-light" :disabled="page>=pages" @click="page++">{{t('Sau','Next')}}</button>
  </div>
  <div class="table-wrap"><table><thead><tr>
   <th><button class="plan-link" @click="asc=!asc">{{t('Tên gói','Plan')}} {{asc?'↑':'↓'}}</button></th>
   <th>{{t('Lưu lượng/tháng','Monthly traffic')}}</th><th>{{t('Đĩa','Disk')}}</th><th>Web</th><th>DB / web</th>
   <th>{{t('Thuê bao hiện tại','Active subscriptions')}}</th><th>{{t('Trạng thái','Status')}}</th><th>{{t('Thao tác','Actions')}}</th>
  </tr></thead><tbody><tr v-for="p in rows" :key="p.planId">
   <td><button class="plan-link" :disabled="busy" @click="open(p)">{{p.displayName}}</button><small>{{p.planCode}}</small></td>
   <td>{{amount(p.bandwidthQuotaMbMonth)}}</td><td>{{amount(p.diskQuotaMb)}}</td><td>{{p.maxWebsites}}</td><td>{{p.maxDatabasesPerSite}}</td>
   <td>{{p.activeSubscriptions??'—'}}</td><td>{{p.enabled?t('Đang cấp','Enabled'):t('Ngừng cấp','Disabled')}}</td>
   <td><button class="plan-light" :disabled="busy" @click="open(p,true)">{{t('Sao chép','Copy')}}</button></td>
  </tr><tr v-if="!rows.length"><td colspan="8">{{busy?t('Đang tải…','Loading…'):t('Không tìm thấy gói','No plans found')}}</td></tr></tbody></table></div>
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
