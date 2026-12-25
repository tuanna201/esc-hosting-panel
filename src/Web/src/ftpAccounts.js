import {crumbs,matches,pageOf} from './pleskPage.js';
// FTP Access of one domain, in the Plesk layout: several FTPS accounts (home directory, permission, status), the
// single SFTP profile, bulk actions, per-account edit and password change. The panel never accepts or stores a
// password: the Agent generates it and it is shown once. Home directories are relative to the website folder.
const RESERVED=/^(con|prn|aux|nul|com[1-9]|lpt[1-9])$/i;
const RESERVED_LOGINS=['administrator','admin','guest','system','root','ftp','anonymous','defaultaccount','wdagutilityaccount','iusr','iis_iusrs','network','service','local','users'];
export function validLogin(v){
 const s=String(v||'');
 return /^[A-Za-z][A-Za-z0-9_-]{2,19}$/.test(s)&&!RESERVED_LOGINS.includes(s.toLowerCase());
}
// Mirrors the server rule so mistakes show before sending. Returns null when the path is not acceptable.
export function normalizeHome(input){
 const v=String(input??'').trim();
 if(v.length>200||/[\\:\u0000-\u001f]/.test(v)||v.startsWith('//'))return null;
 const parts=v.split('/').filter(Boolean);
 if(parts.length>12)return null;
 for(const p of parts){
  if(p==='.'||p==='..'||p.length>64||/[. ]$/.test(p)||p.startsWith(' ')||!/^[A-Za-z0-9._ -]+$/.test(p))return null;
  if(RESERVED.test((p.split('.')[0]||'').trimEnd())||p.toLowerCase().startsWith('.esc-'))return null;
 }
 return parts.join('/');
}
export function filterAccounts(rows,query){
 return (rows||[]).filter(a=>matches(a.loginName,query)||matches(a.homeDir,query)||matches(a.protocol==='ftp'?'ftps':'sftp',query));
}
export function availableProtocols(rows){
 const used=new Set((rows||[]).filter(a=>a.protocol==='sftp').map(a=>a.protocol));
 return used.has('sftp')?['ftp']:['ftp','sftp'];
}
export function ftpStatus(a){
 if(a.removing)return 'removing';
 if(!a.enabled)return 'suspended';
 if(a.protocol==='ftp'&&a.passwordPending)return 'awaiting';
 return 'active';
}
export function homeLabel(a){
 if(a.protocol==='sftp')return '—';
 return '/'+(a.homeDir||'');
}
export function sortRows(rows,key,dir){
 const val=a=>key==='status'?ftpStatus(a):key==='home'?(a.homeDir||''):key==='created'?String(a.createdUtc||''):String(a.loginName||'').toLowerCase();
 const sign=dir==='desc'?-1:1;
 return [...rows].sort((x,y)=>val(x)<val(y)?-sign:val(x)>val(y)?sign:0);
}
// A rough strength reading of the generated password that is shown once (length and character classes).
export function passwordStrength(pw){
 const s=String(pw||'');
 const classes=[/[a-z]/,/[A-Z]/,/[0-9]/,/[^A-Za-z0-9]/].filter(r=>r.test(s)).length;
 const score=s.length<12?0:s.length<16||classes<3?1:s.length<24?2:3;
 return {score,classes,length:s.length};
}
export function homeSuggestions(rows){
 return [...new Set(['uploads','public','private','logs',...(rows||[]).filter(a=>a.protocol==='ftp'&&a.homeDir).map(a=>a.homeDir)])].sort();
}
export function createPayload(f){
 return {loginName:String(f.loginName||'').trim(),homeDir:normalizeHome(f.homeDir)??'',permission:f.permission==='read'?'read':'readwrite',enabled:!!f.enabled};
}
export function updatePayload(f){
 return {homeDir:normalizeHome(f.homeDir)??'',permission:f.permission==='read'?'read':'readwrite'};
}
// The exact PUT body that turns an SFTP profile off. Login and key handling are unchanged.
export function disablePayload(a){
 return {protocol:a.protocol,loginName:a.loginName,sshPublicKey:null,listenPort:a.protocol==='ftp'?a.listenPort:null,enabled:false};
}
export function savePayload(f){
 const ftp=f.protocol==='ftp';
 return {protocol:f.protocol,loginName:String(f.loginName||'').trim(),sshPublicKey:ftp?null:String(f.sshPublicKey||'').trim(),listenPort:ftp?Number(f.listenPort):null,enabled:!!f.enabled};
}
export default {
 props:{lang:String,hostname:String,accounts:Array,busy:Boolean,error:String,credential:String,siteReady:Boolean,sites:{type:Array,default:()=>[]},siteId:String,notice:String},
 emits:['crumb','create','update','bulk','save','disable','reveal','dismiss','refresh','site'],
 data(){return {query:'',size:10,pageNo:0,selected:[],sortKey:'name',sortDir:'asc',drawer:null,form:this.blank(),formError:'',confirm:null,showPassword:false,copied:false,poll:null};},
 computed:{
  vi(){return this.lang==='vi';},
  path(){return crumbs(this.hostname,this.lang);},
  filtered(){return sortRows(filterAccounts(this.accounts,this.query),this.sortKey,this.sortDir);},
  view(){return pageOf(this.filtered,this.size==='all'?'all':Number(this.size),this.pageNo);},
  suggestions(){return homeSuggestions(this.accounts);},
  selectedRows(){return (this.accounts||[]).filter(a=>this.selected.includes(a.accessId));},
  hasSftp(){return (this.accounts||[]).some(a=>a.protocol==='sftp');},
  anyPending(){return (this.accounts||[]).some(a=>a.protocol==='ftp'&&a.enabled&&a.passwordPending);},
  strength(){return passwordStrength(this.credential);},
  allChecked(){return this.view.rows.length>0&&this.view.rows.every(r=>this.selected.includes(r.accessId));}
 },
 watch:{
  anyPending:{immediate:true,handler(v){
   // The Agent issues new passwords in the background; keep the list fresh until they are ready.
   if(this.poll){clearInterval(this.poll);this.poll=null;}
   if(v&&typeof setInterval==='function')this.poll=setInterval(()=>{if(!this.busy)this.$emit('refresh');},5000);
  }},
  credential(){this.showPassword=false;this.copied=false;}
 },
 beforeUnmount(){if(this.poll)clearInterval(this.poll);},
 methods:{
  t(a,b){return this.vi?a:b;},
  blank(){return {protocol:'ftp',loginName:'',homeDir:'',permission:'readwrite',enabled:true,sshPublicKey:'',editing:null};},
  statusText(a){
   const s=ftpStatus(a);
   return s==='removing'?this.t('Đang xóa','Removing'):s==='suspended'?this.t('Tạm ngừng','Suspended'):s==='awaiting'?this.t('Đang tạo mật khẩu','Creating password'):this.t('Hoạt động','Active');
  },
  permText(a){return a.protocol==='sftp'?this.t('Chỉ khóa SSH','SSH key only'):a.permission==='read'?this.t('Chỉ đọc','Read only'):this.t('Đọc và ghi','Read and write');},
  homeLabel(a){return homeLabel(a);},
  createdText(a){return a.createdUtc?String(a.createdUtc).slice(0,10):'—';},
  sort(key){if(this.sortKey===key)this.sortDir=this.sortDir==='asc'?'desc':'asc';else{this.sortKey=key;this.sortDir='asc';}this.pageNo=0;},
  ariaSort(key){return this.sortKey===key?(this.sortDir==='asc'?'ascending':'descending'):'none';},
  toggleAll(e){const ids=this.view.rows.filter(r=>!r.removing).map(r=>r.accessId);this.selected=e.target.checked?[...new Set([...this.selected,...ids])]:this.selected.filter(i=>!ids.includes(i));},
  openAdd(){this.form=this.blank();this.formError='';this.drawer='add';},
  openEdit(a){this.form={...this.blank(),protocol:a.protocol,loginName:a.loginName,homeDir:a.homeDir||'',permission:a.permission||'readwrite',editing:a.accessId};this.formError='';this.drawer='edit';},
  closeDrawer(){this.drawer=null;this.formError='';},
  generatedNote(){return this.t('Mật khẩu 40 ký tự do máy chủ tự sinh, chỉ hiển thị một lần sau khi tài khoản được kích hoạt. Hệ thống không nhận hay lưu mật khẩu do người dùng nhập.','A 40-character password is generated on the server and shown only once after the account is activated. The panel never accepts or stores a password you type.');},
  submit(){
   const f=this.form;
   if(f.protocol==='sftp'){
    if(!/^[A-Za-z0-9._-]{3,32}$/.test(String(f.loginName||'').trim())){this.formError=this.t('Tên đăng nhập không hợp lệ.','Invalid login name.');return;}
    this.$emit('save',savePayload({protocol:'sftp',loginName:f.loginName,sshPublicKey:f.sshPublicKey,enabled:f.enabled}));
    this.drawer=null;return;
   }
   if(this.drawer==='add'&&!validLogin(f.loginName)){this.formError=this.t('Tên đăng nhập: 3–20 ký tự, bắt đầu bằng chữ cái, chỉ gồm chữ, số, - và _; không dùng tên hệ thống (admin, guest…).','Login: 3–20 characters, starting with a letter, only letters, digits, - and _; system names (admin, guest…) are not allowed.');return;}
   if(normalizeHome(f.homeDir)===null){this.formError=this.t('Thư mục gốc không hợp lệ. Dùng đường dẫn tương đối trong thư mục website, không dùng .. hoặc ổ đĩa.','Invalid home directory. Use a path inside the website folder, without .. or drive letters.');return;}
   if(this.drawer==='edit')this.$emit('update',f.editing,updatePayload(f));
   else this.$emit('create',createPayload(f));
   this.drawer=null;
  },
  ask(action){const rows=this.selectedRows.filter(a=>!a.removing);if(!rows.length)return;this.confirm={action,rows};},
  runConfirmed(){const c=this.confirm;this.confirm=null;if(!c)return;this.$emit('bulk',c.action,c.rows);this.selected=[];},
  rowAction(action,a){this.confirm={action,rows:[a]};},
  async copy(){try{await navigator.clipboard.writeText(this.credential);this.copied=true;}catch{this.copied=false;}},
  confirmTitle(){
   const a=this.confirm?.action;
   return a==='remove'?this.t('Xóa tài khoản FTP','Delete FTP accounts'):a==='disable'?this.t('Tạm ngừng tài khoản FTP','Suspend FTP accounts'):a==='enable'?this.t('Kích hoạt tài khoản FTP','Activate FTP accounts'):this.t('Đổi mật khẩu','Change password');
  },
  confirmBody(){
   const a=this.confirm?.action;
   if(a==='remove')return this.t('Tài khoản FTPS bị xóa khỏi máy chủ cùng quyền truy cập thư mục; tệp của website được giữ nguyên. SFTP chỉ bị tắt, hồ sơ và khóa được giữ.','FTPS accounts are deleted from the server together with their folder access; website files are kept. SFTP is only turned off and its profile and key are kept.');
   if(a==='disable')return this.t('Tài khoản không đăng nhập được cho đến khi kích hoạt lại; mật khẩu hiện tại được giữ.','The accounts cannot sign in until re-activated; their current password is kept.');
   if(a==='enable')return this.t('Tài khoản mới kích hoạt lần đầu sẽ nhận mật khẩu tự sinh, hiển thị một lần.','Accounts activated for the first time get a generated password, shown once.');
   return this.t('Mật khẩu hiện tại bị vô hiệu ngay khi Agent áp dụng; mật khẩu mới chỉ hiển thị một lần.','The current password stops working as soon as the Agent applies the change; the new password is shown only once.');
  }
 },
 template:`<section class="plesk-tool-page ftp-accounts-page">
 <nav class="plesk-crumbs" :aria-label="t('Đường dẫn','Breadcrumb')"><template v-for="(c,i) in path" :key="i"><a v-if="i<path.length-1" href="#" @click.prevent="$emit('crumb',c.page)">{{c.label}}</a><span v-else aria-current="page">{{c.label}}</span><span v-if="i<path.length-1" aria-hidden="true"> › </span></template></nav>
 <p v-if="!siteReady" class="notice" role="status">{{t('Hãy mở trang này từ danh sách Tên miền hoặc Thuê bao để chọn đúng tên miền.','Open this page from the Domains or Subscriptions list to pick a domain.')}}</p>
 <h2>{{t('Truy cập FTP','FTP Access')}} — {{hostname}}</h2>
 <p>{{t('Tạo và quản lý tài khoản FTP của website: thư mục gốc, quyền đọc/ghi và trạng thái của từng tài khoản.','Create and manage the FTP accounts of the website: home directory, read/write permission and status of each account.')}}</p>
 <label v-if="sites.length>1" class="plesk-site-switch">{{t('Tên miền trong thuê bao','Domain in this subscription')}}<select :value="siteId" :disabled="busy" @change="$emit('site',$event.target.value)"><option v-for="s in sites" :key="s.siteId" :value="s.siteId">{{s.hostname}}</option></select></label>
 <p class="notice">{{t('FTPS dùng cổng riêng và bắt buộc TLS (cần chứng chỉ SSL của tên miền). Mỗi website có một hồ sơ SFTP dùng khóa công khai. Người dùng FTPS chỉ có quyền NTFS trên thư mục gốc của chính họ.','FTPS uses a dedicated port and requires TLS (the domain needs an SSL certificate). Each website has one SFTP profile that uses a public key. FTPS users only get NTFS rights on their own home directory.')}}</p>
 <div class="plesk-toolbar" role="toolbar" :aria-label="t('Thao tác','Actions')">
  <button type="button" class="primary-button" :disabled="busy||!siteReady" @click="openAdd">+ {{t('Thêm tài khoản FTP','Add FTP account')}}</button>
  <button type="button" class="language" data-action="remove" :disabled="busy||!selectedRows.length" @click="ask('remove')">{{t('Xóa','Delete')}}</button>
  <button type="button" class="language" data-action="enable" :disabled="busy||!selectedRows.length" @click="ask('enable')">{{t('Kích hoạt','Activate')}}</button>
  <button type="button" class="language" data-action="disable" :disabled="busy||!selectedRows.length" @click="ask('disable')">{{t('Tạm ngừng','Suspend')}}</button>
  <button type="button" class="language" data-action="resetPassword" :disabled="busy||!selectedRows.length" @click="ask('resetPassword')">{{t('Đổi mật khẩu','Change password')}}</button>
  <button type="button" class="language" :disabled="busy||!siteReady" @click="$emit('refresh')">{{t('Làm mới','Refresh')}}</button>
  <label class="plesk-search"><span class="sr-only">{{t('Tìm kiếm','Search')}}</span><input v-model="query" type="search" maxlength="64" :placeholder="t('Tìm tên hoặc thư mục…','Search name or directory…')" @input="pageNo=0"></label>
 </div>
 <p v-if="notice" class="notice" role="status">{{notice}}</p>
 <p v-if="error" role="alert" class="notice">{{error}}</p>
 <div v-if="credential" class="notice ftp-credential" role="status"><strong>{{t('Mật khẩu FTPS — lưu ngay, chỉ hiển thị một lần:','FTPS password — save it now, shown only once:')}}</strong>
  <div class="actions"><input class="ftp-password" :type="showPassword?'text':'password'" :value="credential" readonly :aria-label="t('Mật khẩu','Password')" autocomplete="off">
   <button type="button" class="language" @click="showPassword=!showPassword">{{showPassword?t('Ẩn','Hide'):t('Hiện','Show')}}</button>
   <button type="button" class="language" @click="copy">{{copied?t('Đã chép','Copied'):t('Sao chép','Copy')}}</button></div>
  <p class="hint" data-strength :data-score="strength.score">{{t('Độ mạnh','Strength')}}: {{[t('Yếu','Weak'),t('Trung bình','Fair'),t('Mạnh','Strong'),t('Rất mạnh','Very strong')][strength.score]}} · {{strength.length}} {{t('ký tự','characters')}}</p>
  <button type="button" @click="$emit('dismiss')">{{t('Đã lưu','I saved it')}}</button></div>
 <p class="plesk-total">{{t('Tổng cộng','Total')}} {{filtered.length}} {{t('mục','items')}}<template v-if="selected.length"> · {{selected.length}} {{t('đã chọn','selected')}}</template></p>
 <div class="table-wrap customer-table" v-if="view.rows.length"><table>
  <thead><tr><th class="chk"><input type="checkbox" :checked="allChecked" :aria-label="t('Chọn tất cả','Select all')" @change="toggleAll"></th>
   <th :aria-sort="ariaSort('name')"><button type="button" class="link-button" @click="sort('name')">{{t('Tên người dùng','User name')}}</button></th>
   <th>{{t('Loại','Type')}}</th>
   <th :aria-sort="ariaSort('home')"><button type="button" class="link-button" @click="sort('home')">{{t('Thư mục gốc','Home directory')}}</button></th>
   <th>{{t('Quyền','Permission')}}</th>
   <th :aria-sort="ariaSort('status')"><button type="button" class="link-button" @click="sort('status')">{{t('Trạng thái','Status')}}</button></th>
   <th :aria-sort="ariaSort('created')"><button type="button" class="link-button" @click="sort('created')">{{t('Ngày tạo','Created')}}</button></th>
   <th>{{t('Mật khẩu','Password')}}</th><th>{{t('Thao tác','Actions')}}</th></tr></thead>
  <tbody><tr v-for="a in view.rows" :key="a.accessId" :data-status="a.protocol+':'+(a.removing?'removing':a.enabled?'on':'off')">
   <td class="chk"><input type="checkbox" v-model="selected" :value="a.accessId" :disabled="a.removing" :aria-label="a.loginName"></td>
   <td>{{a.loginName}}</td><td>{{a.protocol==='ftp'?'FTPS':'SFTP'}}<span v-if="a.protocol==='ftp'&&a.listenPort"> :{{a.listenPort}}</span></td>
   <td><code>{{homeLabel(a)}}</code></td><td>{{permText(a)}}</td><td>{{statusText(a)}}</td><td>{{createdText(a)}}</td>
   <td><span v-if="a.protocol==='sftp'">{{a.hasSshKey?t('Khóa SSH ✓','SSH key ✓'):'—'}}</span>
    <span v-else-if="a.removing||!a.enabled">—</span>
    <span v-else-if="a.passwordPending">{{t('Đang tạo…','Creating…')}}</span>
    <button v-else type="button" :disabled="busy" @click="$emit('reveal',a)">{{t('Xem mật khẩu một lần','Reveal password once')}}</button></td>
   <td class="actions-cell"><template v-if="!a.removing">
    <button type="button" class="language" :disabled="busy||a.protocol==='sftp'" @click="openEdit(a)">{{t('Sửa','Edit')}}</button>
    <button type="button" class="language" :disabled="busy||a.protocol==='sftp'||!a.enabled" @click="rowAction('resetPassword',a)">{{t('Đổi mật khẩu','Change password')}}</button>
    <button type="button" class="language" :disabled="busy" @click="rowAction(a.enabled?'disable':'enable',a)">{{a.enabled?t('Tạm ngừng','Suspend'):t('Kích hoạt','Activate')}}</button></template></td></tr></tbody>
 </table></div>
 <p v-else-if="!busy">{{t('Chưa có tài khoản FTP. Chọn “Thêm tài khoản FTP”.','No FTP accounts yet. Choose “Add FTP account”.')}}</p>
 <div class="domain-pagination"><label>{{t('Số mục mỗi trang','Items per page')}}<select v-model="size" @change="pageNo=0"><option :value="10">10</option><option :value="25">25</option><option :value="100">100</option><option value="all">{{t('Tất cả','All')}}</option></select></label>
  <button type="button" class="language" :disabled="view.page===0" @click="pageNo=view.page-1">{{t('Trước','Previous')}}</button><span>{{view.page+1}}/{{view.pageCount}}</span><button type="button" class="language" :disabled="view.page+1>=view.pageCount" @click="pageNo=view.page+1">{{t('Sau','Next')}}</button></div>

 <div v-if="drawer" class="plesk-drawer-backdrop" data-dialog="ftp-account" @click.self="closeDrawer"><form class="plesk-drawer onboarding-step" role="dialog" aria-labelledby="ftp-drawer-title" @submit.prevent="submit" @keydown.esc="closeDrawer">
  <h3 id="ftp-drawer-title">{{drawer==='edit'?t('Sửa tài khoản FTP','Edit FTP account'):t('Thêm tài khoản FTP','Add FTP account')}}</h3>
  <div class="fields">
   <label v-if="drawer==='add'&&!hasSftp">{{t('Loại','Type')}}<select v-model="form.protocol"><option value="ftp">FTPS</option><option value="sftp">SFTP</option></select></label>
   <label>{{t('Tên người dùng','User name')}}<input v-model="form.loginName" :readonly="drawer==='edit'" maxlength="32" required autocomplete="off" autocapitalize="off"></label>
   <template v-if="form.protocol==='ftp'">
    <label>{{t('Thư mục gốc (trong thư mục website)','Home directory (inside the website folder)')}}<span class="ftp-home"><span aria-hidden="true">/</span><input v-model="form.homeDir" list="ftp-home-options" maxlength="200" :placeholder="t('để trống = thư mục gốc website','empty = website root')" autocomplete="off"></span></label>
    <datalist id="ftp-home-options"><option v-for="h in suggestions" :key="h" :value="h"></option></datalist>
    <label>{{t('Quyền','Permission')}}<select v-model="form.permission"><option value="readwrite">{{t('Đọc và ghi','Read and write')}}</option><option value="read">{{t('Chỉ đọc','Read only')}}</option></select></label>
   </template>
   <label v-else>SSH Public Key<textarea v-model="form.sshPublicKey" rows="4" maxlength="2048" required></textarea></label>
  </div>
  <p v-if="form.protocol==='ftp'" class="hint">{{generatedNote()}}</p>
  <label v-if="drawer==='add'"><input type="checkbox" v-model="form.enabled">{{t('Kích hoạt ngay (cần chứng chỉ SSL của tên miền)','Activate now (the domain needs an SSL certificate)')}}</label>
  <p v-if="formError" role="alert">{{formError}}</p>
  <div class="actions"><button :disabled="busy">{{t('OK','OK')}}</button><button type="button" class="language" @click="closeDrawer">{{t('Hủy','Cancel')}}</button></div></form></div>

 <div v-if="confirm" class="plesk-drawer-backdrop" data-dialog="ftp-confirm" @click.self="confirm=null"><form class="plesk-drawer onboarding-step" role="alertdialog" aria-labelledby="ftp-confirm-title" @submit.prevent="runConfirmed" @keydown.esc="confirm=null">
  <h3 id="ftp-confirm-title">{{confirmTitle()}}</h3>
  <p>{{confirmBody()}}</p>
  <ul><li v-for="r in confirm.rows" :key="r.accessId">{{r.loginName}} <small>({{r.protocol==='ftp'?'FTPS':'SFTP'}})</small></li></ul>
  <div class="actions"><button :disabled="busy">{{t('Xác nhận','Confirm')}}</button><button type="button" class="language" @click="confirm=null">{{t('Hủy','Cancel')}}</button></div></form></div>
 </section>`
};
