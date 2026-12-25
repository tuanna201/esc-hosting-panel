// Plesk-style grouped hub for "Tools & Settings". Pure data plus a thin template: entries navigate to existing admin pages; planned ones are shown disabled.
export function hubGroups(){
 return [
  {id:'security',vi:'Bảo mật',en:'Security',items:[{id:'account',vi:'Phiên, MFA và thiết bị tin cậy',en:'Sessions, MFA and trusted devices'},{id:'audit',vi:'Nhật ký hoạt động',en:'Audit log'},{vi:'Danh sách IP được phép (admin)',en:'Admin IP allowlist',planned:true}]},
  {id:'services',vi:'Dịch vụ & Tài nguyên',en:'Services & Resources',items:[{id:'servers',vi:'Máy chủ Windows, runtime PHP/ASP.NET, máy chủ CSDL',en:'Windows servers, PHP/ASP.NET runtimes, database servers'},{id:'monitoring',vi:'Giám sát máy chủ',en:'Server monitoring'},{id:'processes',vi:'Danh sách tiến trình',en:'Process list'},{vi:'Khởi động lại dịch vụ máy chủ',en:'Restart server services',planned:true}]},
  {id:'tasks',vi:'Tác vụ & Sao lưu',en:'Tasks & Backup',items:[{id:'backup',vi:'Sao lưu & Phục hồi',en:'Backup & Restore'},{id:'migrations',vi:'Migration Hosting',en:'Hosting migration'},{id:'recovery',vi:'Khôi phục tác vụ',en:'Job recovery'}]},
  {id:'notifications',vi:'Thông báo',en:'Notifications',items:[{id:'alerts',vi:'Trung tâm cảnh báo',en:'Alert center'},{vi:'Cấu hình email cảnh báo',en:'Alert email settings',planned:true}]},
  {id:'api',vi:'API',en:'API',items:[{anchor:'tools-api',vi:'Partner API key và kiểm tra sức khỏe API',en:'Partner API keys and API health check'}]},
  {id:'system',vi:'Hệ thống panel',en:'Panel system',items:[{anchor:'tools-api',vi:'Phiên bản và trạng thái API',en:'Version and API status'},{vi:'Cập nhật panel và giao diện',en:'Panel updates and appearance',planned:true}]}
 ];
}
export default {
 props:{lang:String,version:String,status:String},
 emits:['navigate'],
 setup(){return {groups:hubGroups()};},
 template:`<div class="tools-hub" data-page="tools-hub"><p class="notice">{{lang==='vi'?'Công cụ & Cài đặt quản trị máy chủ, chia nhóm như Plesk. Mục "Sắp có" chưa được triển khai.':'Server administration tools grouped like Plesk. Items marked "Planned" are not implemented yet.'}}</p>
 <section v-for="g in groups" :key="g.id" :data-group="g.id" class="hub-group"><h3>{{g[lang]}}</h3><ul>
 <li v-for="i in g.items" :key="i.vi"><button v-if="i.id" type="button" class="linklike" @click="$emit('navigate',i.id)">{{i[lang]}}</button><a v-else-if="i.anchor" :href="'#'+i.anchor" class="plesk-link">{{i[lang]}}</a><span v-else class="planned">{{i[lang]}}</span><small v-if="i.planned" class="planned-tag">{{lang==='vi'?'Sắp có':'Planned'}}</small></li></ul></section>
 <p class="notice">ESC Hosting Panel · {{version||'—'}} · API {{status}}</p></div>`
};
