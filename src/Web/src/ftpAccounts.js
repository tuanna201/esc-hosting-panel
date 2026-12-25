import {crumbs,matches,pageOf} from './pleskPage.js';
// FTP accounts of one domain, in the Plesk layout. The existing transfer-access API keeps at most one
// profile per protocol per website, so "remove" disables a profile; the record and its login are kept.
export function filterAccounts(rows,query){
 return (rows||[]).filter(a=>matches(a.loginName,query)||matches(a.protocol==='ftp'?'ftps':'sftp',query));
}
export function availableProtocols(rows){
 const used=new Set((rows||[]).map(a=>a.protocol));
 return ['ftp','sftp'].filter(p=>!used.has(p));
}
// The exact PUT body that turns a profile off. Login, port and key handling are unchanged.
export function disablePayload(a){
 return {protocol:a.protocol,loginName:a.loginName,sshPublicKey:null,listenPort:a.protocol==='ftp'?a.listenPort:null,enabled:false};
}
export function savePayload(f){
 const ftp=f.protocol==='ftp';
 return {protocol:f.protocol,loginName:String(f.loginName||'').trim(),sshPublicKey:ftp?null:String(f.sshPublicKey||'').trim(),listenPort:ftp?Number(f.listenPort):null,enabled:!!f.enabled};
}
export default {
 props:{lang:String,hostname:String,accounts:Array,busy:Boolean,error:String,credential:String,siteReady:Boolean},
 emits:['crumb','save','disable','activate','reveal','dismiss','refresh'],
 data(){return {query:'',size:10,pageNo:0,selected:[],adding:false,form:{protocol:'ftp',loginName:'',sshPublicKey:'',listenPort:21000,enabled:false},confirming:false};},
 computed:{
  vi(){return this.lang==='vi';},
  path(){return crumbs(this.hostname,this.lang);},
  filtered(){return filterAccounts(this.accounts,this.query);},
  view(){return pageOf(this.filtered,this.size==='all'?'all':Number(this.size),this.pageNo);},
  free(){return availableProtocols(this.accounts);},
  allChecked(){return this.view.rows.length>0&&this.view.rows.every(r=>this.selected.includes(r.accessId));}
 },
 methods:{
  t(a,b){return this.vi?a:b;},
  toggleAll(e){const ids=this.view.rows.map(r=>r.accessId);this.selected=e.target.checked?[...new Set([...this.selected,...ids])]:this.selected.filter(i=>!ids.includes(i));},
  openAdd(){this.form={protocol:this.free[0]||'ftp',loginName:'',sshPublicKey:'',listenPort:21000,enabled:false};this.adding=true;},
  submit(){this.$emit('save',savePayload(this.form));this.adding=false;},
  remove(){const rows=(this.accounts||[]).filter(a=>this.selected.includes(a.accessId));if(!rows.length)return;this.$emit('disable',rows);this.selected=[];this.confirming=false;}
 },
 template:`<section class="plesk-tool-page ftp-accounts-page">
 <nav class="plesk-crumbs" :aria-label="t('Đường dẫn','Breadcrumb')"><template v-for="(c,i) in path" :key="i"><a v-if="i<path.length-1" href="#" @click.prevent="$emit('crumb',c.page)">{{c.label}}</a><span v-else aria-current="page">{{c.label}}</span><span v-if="i<path.length-1" aria-hidden="true"> › </span></template></nav>
 <p v-if="!siteReady" class="notice" role="status">{{t('Hãy mở trang này từ danh sách Tên miền hoặc Thuê bao để chọn đúng tên miền.','Open this page from the Domains or Subscriptions list to pick a domain.')}}</p>
 <h2>{{t('Tài khoản FTP của','FTP accounts of')}} {{hostname}}</h2>
 <p>{{t('Tại đây bạn có thể tạo mới hoặc quản lý các Tài khoản FTP hiện có.','Here you can create or manage existing FTP accounts.')}}</p>
 <p class="notice">{{t('Tài khoản FTPS dùng cổng riêng và bắt buộc TLS; mật khẩu do Agent sinh ra và chỉ xem được một lần. SFTP dùng public key.','FTPS uses a dedicated port and requires TLS; the Agent generates the password and it can be revealed only once. SFTP uses a public key.')}}</p>
 <div class="plesk-toolbar">
  <button type="button" class="primary-button" :disabled="busy||!siteReady||!free.length" @click="openAdd">+ {{t('Thêm tài khoản FTP','Add FTP account')}}</button>
  <button type="button" class="language" :disabled="busy||!selected.length" @click="confirming=true">{{t('Gỡ bỏ','Remove')}}</button>
  <button type="button" class="language" :disabled="busy||!siteReady" @click="$emit('refresh')">{{t('Làm mới','Refresh')}}</button>
  <label class="plesk-search"><span class="sr-only">{{t('Tìm kiếm','Search')}}</span><input v-model="query" type="search" maxlength="64" :placeholder="t('Tìm tài khoản…','Search accounts…')" @input="pageNo=0"></label>
 </div>
 <p v-if="!free.length&&accounts&&accounts.length" class="hint">{{t('Mỗi website có tối đa một hồ sơ FTPS và một hồ sơ SFTP; đã dùng hết.','Each website has at most one FTPS and one SFTP profile; both are in use.')}}</p>
 <div v-if="confirming" class="notice" role="alertdialog" aria-live="assertive"><p>{{t('Gỡ bỏ sẽ tắt truy cập của '+selected.length+' tài khoản đã chọn. Hồ sơ và tên đăng nhập vẫn được giữ để bật lại sau.','Removing turns off '+selected.length+' selected account(s). The profile and login are kept so you can re-enable them.')}}</p><div class="actions"><button type="button" :disabled="busy" @click="remove">{{t('Gỡ bỏ','Remove')}}</button><button type="button" class="language" @click="confirming=false">{{t('Hủy','Cancel')}}</button></div></div>
 <form v-if="adding" class="plesk-add" @submit.prevent="submit"><div class="fields">
  <label>{{t('Loại','Type')}}<select v-model="form.protocol"><option v-for="p in free" :key="p" :value="p">{{p==='ftp'?'FTPS / IIS FTP':'SFTP / OpenSSH'}}</option></select></label>
  <label>{{t('Tên đăng nhập','Login name')}}<input v-model="form.loginName" minlength="3" maxlength="32" required></label>
  <label v-if="form.protocol==='ftp'">{{t('Cổng FTPS','FTPS port')}}<input type="number" min="20000" max="29999" v-model.number="form.listenPort" required></label></div>
  <label v-if="form.protocol==='sftp'">SSH Public Key<textarea v-model="form.sshPublicKey" rows="4" maxlength="2048" required></textarea></label>
  <label><input type="checkbox" v-model="form.enabled">{{t('Kích hoạt ngay (FTPS cần chứng chỉ TLS)','Enable now (FTPS needs a TLS certificate)')}}</label>
  <div class="actions"><button :disabled="busy">{{t('Lưu','Save')}}</button><button type="button" class="language" @click="adding=false">{{t('Hủy','Cancel')}}</button></div></form>
 <p v-if="error" role="alert">{{error}}</p>
 <div v-if="credential" class="notice"><strong>{{t('Mật khẩu FTPS — lưu ngay, chỉ hiển thị một lần:','FTPS password — save now, shown once:')}}</strong><pre>{{credential}}</pre><button type="button" @click="$emit('dismiss')">{{t('Đã lưu','I saved it')}}</button></div>
 <p class="plesk-total">{{t('Tổng cộng','Total')}} {{filtered.length}} {{t('mục','items')}}</p>
 <div class="table-wrap customer-table" v-if="view.rows.length"><table>
  <thead><tr><th class="chk"><input type="checkbox" :checked="allChecked" :aria-label="t('Chọn tất cả','Select all')" @change="toggleAll"></th><th>{{t('Loại','Type')}}</th><th>{{t('Tên','Name')}}</th><th>{{t('Cổng','Port')}}</th><th>{{t('Trạng thái','State')}}</th><th>{{t('Thông tin đăng nhập','Credential')}}</th></tr></thead>
  <tbody><tr v-for="a in view.rows" :key="a.accessId"><td class="chk"><input type="checkbox" v-model="selected" :value="a.accessId" :aria-label="a.loginName"></td>
   <td>{{a.protocol==='ftp'?'FTPS':'SFTP'}}</td><td>{{a.loginName}}</td><td>{{a.listenPort||'—'}}</td><td>{{a.enabled?t('Bật','Enabled'):t('Tắt','Disabled')}}</td>
   <td><span v-if="a.protocol==='sftp'">{{a.hasSshKey?'SSH key ✓':'—'}}</span><button v-else-if="a.enabled" type="button" :disabled="busy" @click="$emit('reveal',a)">{{t('Xem mật khẩu một lần','Reveal password once')}}</button><button v-else type="button" :disabled="busy" @click="$emit('activate',a)">{{t('Kích hoạt sau khi có SSL','Activate after SSL')}}</button></td></tr></tbody>
 </table></div>
 <p v-else-if="!busy">{{t('Chưa có tài khoản FTP.','No FTP accounts yet.')}}</p>
 <div class="domain-pagination"><label>{{t('Số mục mỗi trang','Items per page')}}<select v-model="size" @change="pageNo=0"><option :value="10">10</option><option :value="25">25</option><option :value="100">100</option><option value="all">{{t('Tất cả','All')}}</option></select></label>
  <button type="button" class="language" :disabled="view.page===0" @click="pageNo=view.page-1">{{t('Trước','Previous')}}</button><span>{{view.page+1}}/{{view.pageCount}}</span><button type="button" class="language" :disabled="view.page+1>=view.pageCount" @click="pageNo=view.page+1">{{t('Sau','Next')}}</button></div>
 </section>`
};
