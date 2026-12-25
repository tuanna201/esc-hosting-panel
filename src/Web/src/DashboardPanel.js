import {explain} from './feedback.js';
import {ref, watch, computed} from 'vue';
import {percentUsed} from './panelNavigation.js';
import {SITE_PAGE_SIZE,loadSitePage,healthLabel} from './monitoring.js';
import {Server, Monitor, ShieldCheck, Archive, Layers, Bell, Cable, ChartColumn, Box} from 'lucide-vue-next';
import CpuHistory from './CpuHistory.js';
export default {
 components:{Server, Monitor, ShieldCheck, Archive, Layers, Bell, Cable, ChartColumn, Box, CpuHistory},
 props:['principal','token','tenant','lang','status','version'],
 emits:['navigate','open-site'],
 setup(props){
  const fleet=ref(null), alerts=ref(null), sites=ref(null), subs=ref(null), rows=ref([]), page=ref(0), error=ref([]), busy=ref(false), chosen=ref('');
  const server=computed(()=>fleet.value?.find(s=>s.serverId===chosen.value));
  const host=computed(()=>server.value?.snapshot?.host);
  const ram=computed(()=>host.value?.memory?percentUsed(host.value.memory.availableBytes,host.value.memory.totalBytes):null);
  const overuse=computed(()=>subs.value?.filter(s=>s.quotaState && s.quotaState!=='normal').length??null);
  const openAlerts=computed(()=>alerts.value?.filter(a=>!a.resolvedUtc).length??null);
  let generation=0, controller;
  async function refresh(keepPage=false){
   controller?.abort(); controller=new AbortController();
   const signal=controller.signal, current=++generation, token=props.token, tenant=props.tenant, admin=props.principal?.role==='Admin';
   fleet.value=alerts.value=sites.value=subs.value=null;rows.value=[];if(!keepPage)page.value=0;error.value=[];busy.value=true;
   const get=async(path,assign,label,array=true)=>{
    try {const r=await fetch(path,{headers:{Authorization:'Bearer '+token},cache:'no-store',signal}); if(!r.ok)throw Error('HTTP '+r.status);const data=await r.json();if(current===generation&&!signal.aborted){if(array?!Array.isArray(data):(!data||typeof data!=='object'||!Array.isArray(data.orders)))throw Error('Invalid response');assign(data);}}
    catch(e){if(current===generation&&!signal.aborted)error.value.push(label+': '+explain(e,props.lang));}
   };
   const tasks=[];
   if(admin){tasks.push(get('/api/v1/admin/servers/fleet',d=>{fleet.value=d;if(!d.some(s=>s.serverId===chosen.value))chosen.value=d[0]?.serverId||'';},'Fleet'),get('/api/v1/admin/alerts',d=>alerts.value=d,'Alerts'));}
   if(tenant){const base='/api/v1/tenants/'+encodeURIComponent(tenant);tasks.push(get(base+'/websites',d=>sites.value=d,'Websites'),get(base+'/subscriptions',d=>subs.value=d,'Subscriptions'));}
   await Promise.all(tasks);
   if(current!==generation||signal.aborted)return;
   if(sites.value?.length){
    page.value=Math.min(page.value,Math.ceil(sites.value.length/SITE_PAGE_SIZE)-1);
    const base='/api/v1/tenants/'+encodeURIComponent(tenant)+'/websites/';
    const read=async(id,kind)=>{const r=await fetch(base+encodeURIComponent(id)+'/'+kind,{headers:{Authorization:'Bearer '+token},cache:'no-store',signal});if(!r.ok)throw Error('HTTP '+r.status);return r.json();};
    const result=await loadSitePage(sites.value,page.value,read,signal);
    if(current===generation&&!signal.aborted)rows.value=result;
   }
   if(current===generation&&!signal.aborted)busy.value=false;
  }
  watch(()=>[props.token,props.tenant,props.principal?.role],(_,__,onCleanup)=>{refresh();onCleanup(()=>{generation++;controller?.abort();});},{immediate:true});
  const quotaFlags=computed(()=>subs.value?.filter(s=>s.quotaState&&s.quotaState!=='normal')||[]);
  function changePage(delta){page.value+=delta;refresh(true);}
  return {fleet,alerts,sites,subs,rows,page,SITE_PAGE_SIZE,quotaFlags,changePage,healthLabel,error,busy,chosen,server,host,ram,overuse,openAlerts,refresh,percentUsed};
 },
 template:`<section class="home-overview">
 <div class="dashboard-heading"><div><h2>{{lang==='vi'?'Tình trạng hosting':'Hosting overview'}}</h2><p>{{tenant ? (lang==='vi'?'Tenant đang chọn: ':'Selected tenant: ')+tenant : (lang==='vi'?'Chưa chọn tenant':'No tenant selected')}}</p></div><button type="button" class="language" :disabled="busy" @click="refresh()">{{busy?(lang==='vi'?'Đang tải…':'Loading…'):(lang==='vi'?'Làm mới':'Refresh')}}</button></div>
 <p v-for="e in error" :key="e" role="alert">{{e}}</p>
 <div class="home-columns" :class="{admin:principal.role==='Admin'}">
 <div>
 <article class="summary-tile"><h3><Box :size="18"/>ESC Hosting Panel V.1.1</h3>
 <p>Windows Edition · {{version||'—'}}</p>
 <p>API · {{status}}</p>
 <button v-if="principal.role==='Admin'" @click="$emit('navigate','tools')">{{lang==='vi'?'Công cụ & Cài đặt':'Tools & Settings'}} →</button></article>
  <div v-if="principal.role==='Admin'" class="dashboard-resources"><h3><Server :size="18"/>{{lang==='vi'?'Tài nguyên máy chủ Windows':'Windows server resources'}}</h3><label>{{lang==='vi'?'Máy chủ':'Server'}}<select v-model="chosen"><option value="">—</option><option v-for="s in fleet||[]" :key="s.serverId" :value="s.serverId">{{s.serverId}}</option></select></label><div v-if="server"><p><b>{{host?.machineName??server.serverId}}</b><br>{{server.receivedUtc ? new Date(server.receivedUtc).toLocaleString(lang==='vi'?'vi-VN':'en-US') : '—'}}</p><p>{{lang==='vi'?'Đủ điều kiện cấp phát:':'Placement eligibility:'}} {{server.health?.eligible===true?(lang==='vi'?'Có':'Yes'):(server.health?.reasons?.join(', ')||'—')}}</p><div v-for="r in [{n:'CPU',v:host?.cpuPercent},{n:'RAM',v:ram}]" :key="r.n" class="resource-row"><span>{{r.n}}</span><progress v-if="Number.isFinite(r.v)" :value="r.v" max="100" :aria-label="r.n"></progress><span>{{Number.isFinite(r.v)?r.v+'%':'—'}}</span></div><div v-for="d in host?.disks||[]" :key="d.name" class="resource-row"><span>{{d.name}}</span><progress v-if="percentUsed(d.availableBytes,d.totalBytes)!==null" :value="percentUsed(d.availableBytes,d.totalBytes)" max="100" :aria-label="d.name"></progress><span>{{percentUsed(d.availableBytes,d.totalBytes)??'—'}}%</span></div></div></div>
 <article class="summary-tile"><h3><Archive :size="18"/>{{lang==='vi'?'Backup cần xem (trang hiện tại)':'Backup review (current page)'}}</h3><strong>{{busy||sites===null?'—':rows.filter(r=>r.backup!=='ready').length}}</strong><button @click="$emit('navigate','backup')">Backup Manager</button></article>
 </div><div>
  <article class="summary-tile"><h3><Monitor :size="18"/>{{lang==='vi'?'Website đã đăng ký':'Registered websites'}}</h3><strong>{{sites?.length??'—'}}</strong><button @click="$emit('navigate','websites')">{{lang==='vi'?'Quản lý website':'Manage websites'}}</button></article> <article class="summary-tile"><h3><ShieldCheck :size="18"/>{{lang==='vi'?'SSL cần xem (trang hiện tại)':'SSL review (current page)'}}</h3><strong>{{busy||sites===null?'—':rows.filter(r=>r.ssl!=='issued-record').length}}</strong><button @click="$emit('navigate','websites')">{{lang==='vi'?'Quản lý SSL':'Manage SSL'}}</button></article> <article class="summary-tile"><h3><Layers :size="18"/>{{lang==='vi'?'Gói có cảnh báo quota':'Subscriptions with quota flags'}}</h3><strong>{{overuse??'—'}}</strong><button @click="$emit('navigate','subscriptions')">{{lang==='vi'?'Xem gói':'View subscriptions'}}</button></article>
 </div><div v-if="principal.role==='Admin'">
  <div class="dashboard-note"><h3><Cable :size="24"/>MCP Connection</h3><p>{{lang==='vi'?'Đang thiết kế kết nối AI riêng của ESC. Chưa cấp endpoint/token MCP; không gửi khóa quản trị cho AI.':'ESC AI connection is planned. No MCP endpoint or token is available; never send admin credentials to AI.'}}</p></div>

 <article class="summary-tile"><h3><ChartColumn :size="18"/>CPU · {{host?.cpuPercent!=null?host.cpuPercent+'%':'—'}}</h3>
 <CpuHistory v-if="server" :key="chosen" :token="token" :server="chosen" :lang="lang"/>
 <button @click="$emit('navigate','monitoring')">{{lang==='vi'?'Giám sát':'Monitoring'}} →</button></article>
  <article v-if="principal.role==='Admin'" class="summary-tile"><h3><Bell :size="18"/>{{lang==='vi'?'Máy chủ / Cảnh báo mở':'Servers / Open alerts'}}</h3><strong>{{fleet?.length??'—'}} / {{openAlerts??'—'}}</strong><button @click="$emit('navigate','monitoring')">{{lang==='vi'?'Giám sát':'Monitoring'}}</button></article>
 </div></div>
  <div v-if="tenant" class="dashboard-resources"><h3>{{lang==='vi'?'Kiểm tra SSL & backup theo website':'Website SSL & backup review'}}</h3>
 <p>{{lang==='vi'?'Chỉ dữ liệu ghi nhận từ API; SSL không xác minh binding trực tiếp. Backup ready có manifest và còn retention, không thay thế kiểm tra restore. Mốc xem xét: SSL 30 ngày, backup 7 ngày (không phải SLA).':'Recorded API metadata only; no live SSL binding verification. Ready backup with manifest and retention is not a restore test. Review thresholds: SSL 30 days, backups 7 days (not SLA).'}} </p>
 <p v-if="sites">{{Math.min(page*SITE_PAGE_SIZE+1,sites.length)}}–{{Math.min((page+1)*SITE_PAGE_SIZE,sites.length)}} / {{sites.length}}</p>
 <div v-if="rows.length" class="table-wrap" tabindex="0" :aria-label="lang==='vi'?'Bảng SSL và backup':'SSL and backup table'"><table><thead><tr><th>Website</th><th>{{lang==='vi'?'Truy cập nhanh':'Quick access'}}</th><th>SSL</th><th>{{lang==='vi'?'Chứng chỉ':'Certificates'}}</th><th>Backup</th><th>{{lang==='vi'?'Backup ready gần nhất':'Latest ready backup'}}</th></tr></thead><tbody><tr v-for="r in rows" :key="r.siteId"><td>{{r.name}}</td><td><div class="site-shortcuts">
 <button class="language" @click="$emit('open-site','files',r.siteId)">{{lang==='vi'?'Tệp':'Files'}}</button>
 <button class="language" @click="$emit('open-site','databases',r.siteId)">Database</button>
 <button class="language" @click="$emit('open-site','backup',r.siteId)">Backup</button>
 </div></td><td>{{healthLabel(r.ssl,lang)}}</td><td>{{r.ssl==='unknown'?'—':r.certificates}}</td><td>{{healthLabel(r.backup,lang)}}</td><td>{{r.backupDate??'—'}}</td></tr></tbody></table></div>
 <button :disabled="busy||page===0" @click="changePage(-1)">{{lang==='vi'?'Trang trước':'Previous'}}</button> <button :disabled="busy||!sites||(page+1)*SITE_PAGE_SIZE>=sites.length" @click="changePage(1)">{{lang==='vi'?'Trang sau':'Next'}}</button>
 <h3>{{lang==='vi'?'Gói có cờ quota':'Subscriptions with quota flags'}}</h3><p v-if="subs===null">—</p><p v-else-if="!quotaFlags.length">{{lang==='vi'?'Không có cờ quota ghi nhận.':'No recorded quota flags.'}}</p><ul v-else><li v-for="q in quotaFlags" :key="q.subscriptionId">{{q.subscriptionId}} · {{q.quotaState}}</li></ul>
 </div>
 </section>`
};
