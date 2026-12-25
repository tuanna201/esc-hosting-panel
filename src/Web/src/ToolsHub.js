import {ref,computed,onMounted} from 'vue';
// Plesk-style grouped hub for "Tools & Settings". Pure data plus a thin template: entries navigate to existing admin pages; planned ones are shown disabled.
export function hubGroups(){
 return [
  {id:'security',vi:'Bảo mật',en:'Security',items:[{id:'account',vi:'Phiên, MFA và thiết bị tin cậy',en:'Sessions, MFA and trusted devices'},{id:'sslOverview',vi:'Chứng chỉ SSL của các website',en:'Website SSL certificates'},{id:'audit',vi:'Nhật ký hoạt động',en:'Audit log'},{vi:'Danh sách IP được phép (admin), cấu hình bằng ESC_PANEL_ADMIN_IP_ALLOWLIST',en:'Admin IP allowlist, set with ESC_PANEL_ADMIN_IP_ALLOWLIST',ipStatus:true}]},
  {id:'server',vi:'Quản lý máy chủ',en:'Server management',items:[{id:'serverOverview',vi:'Tổng quan máy chủ: CPU, RAM, ổ đĩa, thời gian hoạt động',en:'Server overview: CPU, RAM, disks, uptime'},{id:'serverServices',vi:'Dịch vụ (IIS, FTP…) và điều khiển có kiểm soát',en:'Services (IIS, FTP…) with controlled actions'},{id:'serverTasks',vi:'Trạng thái tác vụ và sao lưu',en:'Task and backup status'},{id:'serverLogs',vi:'Nhật ký hệ thống panel',en:'Panel system logs'},{id:'serverNotify',vi:'Cấu hình thông báo',en:'Notification settings'},{vi:'Tường lửa, cập nhật Windows, khởi động lại máy chủ',en:'Firewall, Windows updates, server reboot',planned:true}]},
  {id:'services',vi:'Dịch vụ & Tài nguyên',en:'Services & Resources',items:[{id:'servers',vi:'Máy chủ Windows, runtime PHP/ASP.NET, máy chủ CSDL',en:'Windows servers, PHP/ASP.NET runtimes, database servers'},{id:'monitoring',vi:'Giám sát máy chủ',en:'Server monitoring'},{id:'processes',vi:'Danh sách tiến trình',en:'Process list'}]},
  {id:'tasks',vi:'Tác vụ & Sao lưu',en:'Tasks & Backup',items:[{id:'backup',vi:'Sao lưu & Phục hồi',en:'Backup & Restore'},{id:'migrations',vi:'Migration Hosting',en:'Hosting migration'},{id:'recovery',vi:'Khôi phục tác vụ',en:'Job recovery'}]},
  {id:'notifications',vi:'Thông báo',en:'Notifications',items:[{id:'alerts',vi:'Trung tâm cảnh báo',en:'Alert center'}]},
  {id:'api',vi:'API',en:'API',items:[{anchor:'tools-api',vi:'Partner API key và kiểm tra sức khỏe API',en:'Partner API keys and API health check'}]},
  {id:'system',vi:'Hệ thống panel',en:'Panel system',items:[{anchor:'tools-api',vi:'Phiên bản và trạng thái API',en:'Version and API status'},{vi:'Cập nhật panel và giao diện',en:'Panel updates and appearance',planned:true}]}
 ];
}
export default {
 props:{lang:String,version:String,status:String,token:String},
 emits:['navigate'],
 setup(props){
  const ip=ref(null);
  onMounted(async()=>{try{const r=await fetch('/api/v1/admin/ip-allowlist',{headers:{Authorization:'Bearer '+props.token},cache:'no-store'});if(r.ok)ip.value=await r.json();}catch{/* status is informational */}});
  const ipText=computed(()=>!ip.value?'':ip.value.enabled?(props.lang==='vi'?'Đang BẬT: '+ip.value.entries+' mục':'ON: '+ip.value.entries+' entries'):(props.lang==='vi'?'Đang TẮT':'OFF'));
  return {groups:hubGroups(),ipText};
 },
 template:`<div class="tools-hub" data-page="tools-hub"><p class="notice">{{lang==='vi'?'Công cụ & Cài đặt quản trị máy chủ, chia nhóm như Plesk. Mục "Sắp có" chưa được triển khai.':'Server administration tools grouped like Plesk. Items marked "Planned" are not implemented yet.'}}</p>
 <section v-for="g in groups" :key="g.id" :data-group="g.id" class="hub-group"><h3>{{g[lang]}}</h3><ul>
 <li v-for="i in g.items" :key="i.vi"><button v-if="i.id" type="button" class="linklike" @click="$emit('navigate',i.id)">{{i[lang]}}</button><a v-else-if="i.anchor" :href="'#'+i.anchor" class="plesk-link">{{i[lang]}}</a><span v-else class="planned">{{i[lang]}}</span><small v-if="i.ipStatus&&ipText" style="display:block;overflow-wrap:anywhere" data-role="ip-status">{{ipText}}</small><small v-if="i.planned" class="planned-tag">{{lang==='vi'?'Sắp có':'Planned'}}</small></li></ul></section>
 <p class="notice">ESC Hosting Panel · {{version||'—'}} · API {{status}}</p></div>`
};
