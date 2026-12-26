import {crumbs,matches} from './pleskPage.js';
import DatabaseUsers from './DatabaseUsers.js';
// Plesk-style database list for one domain. Only the existing list, create and one-time password reveal
// APIs are wired. Tiles without a backend are disabled and say so.
export function filterDatabases(rows,query){
 return (rows||[]).filter(d=>matches(d.databaseName,query)||matches(d.loginName,query));
}
export const engineLabel=e=>({sqlserver:'MS SQL',mariadb:'MariaDB',mysql:'MySQL',postgresql:'PostgreSQL'}[String(e||'').toLowerCase()]||String(e||''));
export default {
 components:{DatabaseUsers},
 props:{token:String,workspace:String,siteId:String,lang:String,hostname:String,databases:Array,engines:Array,busy:Boolean,error:String,credential:String,siteReady:Boolean,isAdmin:Boolean,engine:String,quotaMb:Number},
 emits:['crumb','create','reveal','dismiss','backup','servers','subscription','update:engine','update:quotaMb'],
 data(){return {query:'',open:[],adding:false,connecting:null,tab:'databases'};},
 computed:{
  vi(){return this.lang==='vi';},
  path(){return crumbs(this.hostname,this.lang);},
  filtered(){return filterDatabases(this.databases,this.query);},
  enabledEngines(){return (this.engines||[]).filter(e=>e.enabled);}
 },
 methods:{
  t(a,b){return this.vi?a:b;},
  engineLabel,
  toggle(id){this.open=this.open.includes(id)?this.open.filter(x=>x!==id):[...this.open,id];},
  submit(){this.$emit('create');this.adding=false;},
  connect(d){this.connecting=d.databaseId;if(d.state==='ready')this.$emit('reveal',d);}
 },
 template:`<section class="plesk-tool-page databases-page">
 <nav class="plesk-crumbs" :aria-label="t('Đường dẫn','Breadcrumb')"><template v-for="(c,i) in path" :key="i"><a v-if="i<path.length-1" href="#" @click.prevent="$emit('crumb',c.page)">{{c.label}}</a><span v-else aria-current="page">{{c.label}}</span><span v-if="i<path.length-1" aria-hidden="true"> › </span></template></nav>
 <p v-if="!siteReady" class="notice" role="status">{{t('Hãy mở trang này từ danh sách Tên miền hoặc Thuê bao để chọn đúng tên miền.','Open this page from the Domains or Subscriptions list to pick a domain.')}}</p>
 <div class="plesk-tabs"><div role="tablist"><button type="button" role="tab" :aria-selected="tab==='databases'" :class="{active:tab==='databases'}" @click="tab='databases'">{{t('Cơ sở dữ liệu','Databases')}}</button><button type="button" role="tab" :aria-selected="tab==='users'" :class="{active:tab==='users'}" :disabled="!siteReady" @click="tab='users'">{{t('Quản lý người dùng','Manage users')}}</button></div>
  <div class="plesk-tab-links"><button v-if="isAdmin" type="button" class="linklike" @click="$emit('servers')">{{t('Máy chủ CSDL','Database servers')}}</button><button type="button" class="linklike" :disabled="!siteReady" @click="$emit('backup')">{{t('Quản lý sao lưu','Manage backups')}}</button></div></div>
 <div v-if="tab==='databases'">
 <p class="notice">{{t('Database và user được tạo trên đúng Windows Server của website. Mật khẩu do Agent sinh và chỉ xem được một lần trong 15 phút. Quota là chính sách mong muốn để giám sát, chưa phải hard quota cho mọi engine.','The database and login are created on the website server. The Agent generates the password and it can be revealed once within 15 minutes. Quota is a monitored target, not a hard limit on every engine.')}}</p>
 <p class="plesk-total">{{t('Tổng cộng','Total')}} {{filtered.length}} {{t('mục','items')}}</p>
 <div class="plesk-toolbar"><button type="button" class="primary-button" :disabled="busy||!siteReady||!enabledEngines.length" @click="adding=!adding">+ {{t('Thêm cơ sở dữ liệu','Add database')}}</button>
  <label class="plesk-search"><span class="sr-only">{{t('Tìm','Search')}}</span><input v-model="query" type="search" maxlength="64" :placeholder="t('Tìm cơ sở dữ liệu…','Search databases…')"></label></div>
 <form v-if="adding" class="plesk-add" @submit.prevent="submit"><div class="fields">
  <label>Engine<select :value="engine" @change="$emit('update:engine',$event.target.value)" required><option v-for="e in enabledEngines" :key="e.engine" :value="e.engine">{{e.engine}} · {{e.version}}</option></select></label>
  <label>{{t('Quota mong muốn (MB)','Desired quota (MB)')}}<input type="number" min="64" max="10240" step="64" :value="quotaMb" @input="$emit('update:quotaMb',Number($event.target.value))" required></label></div>
  <div class="actions"><button :disabled="busy">{{t('Tạo database','Create database')}}</button><button type="button" class="language" @click="adding=false">{{t('Hủy','Cancel')}}</button></div></form>
 <p v-if="error" role="alert">{{error}}</p>
 <div v-if="credential" class="notice"><strong>{{t('Mật khẩu database — lưu ngay, chỉ hiển thị một lần:','Database password — save now, shown once:')}}</strong><pre>{{credential}}</pre><button type="button" @click="$emit('dismiss')">{{t('Đã lưu','I saved it')}}</button></div>
 <div class="plesk-db-head" v-if="filtered.length"><span>{{t('Cơ sở dữ liệu','Database')}}</span><span>{{t('Liên quan tới','Related to')}}</span></div>
 <div v-for="d in filtered" :key="d.databaseId" class="plesk-db" :class="{open:open.includes(d.databaseId)}">
  <div class="plesk-db-row"><button type="button" class="linklike" :aria-expanded="open.includes(d.databaseId)" :aria-label="d.databaseName" @click="toggle(d.databaseId)">{{open.includes(d.databaseId)?'⌃':'⌄'}}</button><strong>{{d.databaseName}}</strong><span>{{t('Liên quan đến','Related to')}} {{hostname}}</span>
   <span class="plesk-db-icons"><button type="button" class="linklike" :title="t('Thông tin kết nối','Connection info')" @click="toggle(d.databaseId)">▤</button><button type="button" class="linklike" disabled :title="t('Chưa hỗ trợ: chưa có API xóa cơ sở dữ liệu','Not supported: no delete API yet')">🗑</button></span></div>
  <div v-if="open.includes(d.databaseId)" class="plesk-db-panel">
   <div class="plesk-tiles">
    <button type="button" class="tile" :disabled="busy||d.state!=='ready'" @click="connect(d)"><span class="tile-icon">🔌</span>{{t('Thông tin kết nối','Connection info')}}</button>
    <button type="button" class="tile" disabled :title="t('Chưa hỗ trợ','Not supported yet')"><span class="tile-icon">⬇</span>{{t('Xuất kết xuất','Export dump')}}</button>
    <button type="button" class="tile" disabled :title="t('Chưa hỗ trợ','Not supported yet')"><span class="tile-icon">⬆</span>{{t('Nhập kết xuất','Import dump')}}</button>
    <button type="button" class="tile" disabled :title="t('Chưa hỗ trợ','Not supported yet')"><span class="tile-icon">⧉</span>{{t('Sao chép cơ sở dữ liệu','Copy database')}}</button>
    <button type="button" class="tile" disabled :title="t('Chưa hỗ trợ','Not supported yet')"><span class="tile-icon">🛠</span>{{t('Kiểm tra và sửa chữa','Check and repair')}}</button>
    <button type="button" class="tile" @click="$emit('subscription')"><span class="tile-icon">🌐</span>{{t('Chuyển tới thuê bao','Go to subscription')}}</button>
   </div>
   <dl v-if="connecting===d.databaseId" class="plesk-conn"><dt>Engine</dt><dd>{{engineLabel(d.engine)}}</dd><dt>Database</dt><dd>{{d.databaseName}}</dd><dt>Login</dt><dd>{{d.loginName}}</dd><dt>{{t('Mật khẩu','Password')}}</dt><dd>{{credential?t('Hiển thị ở khung phía trên (một lần).','Shown in the box above (once).'):t('Đã ẩn; chỉ xem được một lần.','Hidden; it can be revealed only once.')}}</dd></dl>
   <p class="plesk-db-foot"><span>{{t('Lưu trữ','Storage')}} {{engineLabel(d.engine)}}</span><span>{{t('Người dùng','User')}} {{d.loginName}}</span><span>Quota {{d.quotaMb}} MB</span><span>{{t('Trạng thái','State')}} {{d.state}}</span></p>
  </div>
 </div>
 <p v-if="!filtered.length&&!busy">{{t('Chưa có cơ sở dữ liệu.','No databases yet.')}}</p>
 </div>
 <DatabaseUsers v-else-if="siteReady" :token="token" :workspace="workspace" :site-id="siteId" :lang="lang" :databases="databases"/>
 </section>`
};
