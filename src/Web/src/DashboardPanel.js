import {ref, watch, computed} from 'vue';
import {percentUsed} from './panelNavigation.js';
export default {
 props:['principal','token','tenant','lang','status'],
 emits:['navigate'],
 setup(props){
  const fleet=ref(null), alerts=ref(null), sites=ref(null), subs=ref(null), backups=ref(null), ssl=ref(null), error=ref([]), busy=ref(false), chosen=ref('');
  const server=computed(()=>fleet.value?.find(s=>s.serverId===chosen.value));
  const host=computed(()=>server.value?.snapshot?.host);
  const ram=computed(()=>host.value?.memory?percentUsed(host.value.memory.availableBytes,host.value.memory.totalBytes):null);
  const overuse=computed(()=>subs.value?.filter(s=>s.quotaState && s.quotaState!=='normal').length??null);
  const openAlerts=computed(()=>alerts.value?.filter(a=>!a.resolvedUtc).length??null);
  let generation=0, controller;
  async function refresh(){
   controller?.abort(); controller=new AbortController();
   const signal=controller.signal, current=++generation, token=props.token, tenant=props.tenant, admin=props.principal?.role==='Admin';
   fleet.value=alerts.value=sites.value=subs.value=backups.value=ssl.value=null;error.value=[];busy.value=true;chosen.value='';
   const get=async(path,assign,label,array=true)=>{
    try {const r=await fetch(path,{headers:{Authorization:'Bearer '+token},cache:'no-store',signal}); if(!r.ok)throw Error('HTTP '+r.status);const data=await r.json();if(current===generation&&!signal.aborted){if(array?!Array.isArray(data):(!data||typeof data!=='object'||!Array.isArray(data.orders)))throw Error('Invalid response');assign(data);}}
    catch(e){if(current===generation&&!signal.aborted)error.value.push(label+': '+e.message);}
   };
   const tasks=[];
   if(admin){tasks.push(get('/api/v1/admin/servers/fleet',d=>{fleet.value=d;if(d.length===1)chosen.value=d[0].serverId;},'Fleet'),get('/api/v1/admin/alerts',d=>alerts.value=d,'Alerts'));}
   if(tenant){const base='/api/v1/tenants/'+encodeURIComponent(tenant);tasks.push(get(base+'/websites',d=>sites.value=d,'Websites'),get(base+'/subscriptions',d=>subs.value=d,'Subscriptions'));}
   await Promise.all(tasks);
   if(current!==generation||signal.aborted)return;
   if(sites.value?.length===1){const base='/api/v1/tenants/'+encodeURIComponent(tenant)+'/websites/'+encodeURIComponent(sites.value[0].siteId);await Promise.all([get(base+'/backups',d=>backups.value=d,'Backups'),get(base+'/ssl',d=>ssl.value=d,'SSL',false)]);}
   if(current===generation&&!signal.aborted)busy.value=false;
  }
  watch(()=>[props.token,props.tenant,props.principal?.role],(_,__,onCleanup)=>{refresh();onCleanup(()=>{generation++;controller?.abort();});},{immediate:true});
  const latestBackup=computed(()=>backups.value?.slice().sort((a,b)=>String(b.createdUtc).localeCompare(String(a.createdUtc)))[0]);
  const latestReady=computed(()=>backups.value?.filter(b=>b.state==='ready'&&b.manifestSha256).sort((a,b)=>String(b.createdUtc).localeCompare(String(a.createdUtc)))[0]);
  const certificates=computed(()=>{if(!ssl.value)return null;const byHost=new Map();for(const o of ssl.value.orders){if(o.state!=='issued'||!Number.isFinite(Date.parse(o.notAfterUtc)))continue;const prev=byHost.get(o.hostname);if(!prev||Date.parse(o.notAfterUtc)>Date.parse(prev.notAfterUtc))byHost.set(o.hostname,o);}return [...byHost.values()];});
  return {fleet,alerts,sites,subs,backups,ssl,certificates,latestReady,error,busy,chosen,server,host,ram,overuse,openAlerts,latestBackup,refresh,percentUsed};
 },
 template:`<section class="home-overview">
 <div class="dashboard-heading"><div><h2>{{lang==='vi'?'Tình trạng hosting':'Hosting overview'}}</h2><p>{{tenant ? (lang==='vi'?'Tenant đang chọn: ':'Selected tenant: ')+tenant : (lang==='vi'?'Chưa chọn tenant':'No tenant selected')}}</p></div><button type="button" class="language" :disabled="busy" @click="refresh">{{busy?(lang==='vi'?'Đang tải…':'Loading…'):(lang==='vi'?'Làm mới':'Refresh')}}</button></div>
 <p v-for="e in error" :key="e" role="alert">{{e}}</p>
 <div class="dashboard-grid">
 <article class="summary-tile"><small>API</small><strong>{{status}}</strong><p>{{lang==='vi'?'Kết nối API, không phải trạng thái IIS.':'API connection, not IIS readiness.'}}</p></article>
 <article class="summary-tile"><small>{{lang==='vi'?'Website đã đăng ký':'Registered websites'}}</small><strong>{{sites?.length??'—'}}</strong><button @click="$emit('navigate','websites')">{{lang==='vi'?'Quản lý website':'Manage websites'}}</button></article>
 <article class="summary-tile"><small>{{lang==='vi'?'Gói có cảnh báo quota':'Subscriptions with quota flags'}}</small><strong>{{overuse??'—'}}</strong><button @click="$emit('navigate','subscriptions')">{{lang==='vi'?'Xem gói':'View subscriptions'}}</button></article>
 <article v-if="principal.role==='Admin'" class="summary-tile"><small>{{lang==='vi'?'Máy chủ / Cảnh báo mở':'Servers / Open alerts'}}</small><strong>{{fleet?.length??'—'}} / {{openAlerts??'—'}}</strong><button @click="$emit('navigate','monitoring')">{{lang==='vi'?'Giám sát':'Monitoring'}}</button></article>
 <article class="summary-tile"><small>{{lang==='vi'?'Backup gần nhất (khi có đúng một website)':'Latest backup (single-site tenant)'}}</small><strong class="small-value">{{latestBackup?.state??'—'}}</strong><p>{{latestBackup?.createdUtc??(lang==='vi'?'Xem theo website trong Backup Manager.':'View individual sites in Backup Manager.')}}</p><p v-if="latestReady">{{lang==='vi'?'Backup ready có manifest: ':'Ready backup with manifest: '}}{{latestReady.createdUtc}}</p><button @click="$emit('navigate','backup')">Backup Manager</button></article>
 <article class="summary-tile"><small>SSL/TLS</small><template v-if="certificates!==null"><strong>{{certificates.length}}</strong><p>{{lang==='vi'?'Chứng chỉ ghi nhận theo hostname (một website; không xác minh binding trực tiếp).':'Recorded certificates by hostname (single site; not live binding verification).'}}</p><p v-for="cert in certificates.slice(0,3)" :key="cert.hostname">{{cert.hostname}} · {{new Date(cert.notAfterUtc).toLocaleDateString(lang==='vi'?'vi-VN':'en-US')}}</p></template><p v-else>{{lang==='vi'?'Xem chứng chỉ và trạng thái cấp SSL theo từng website.':'Review certificates and issuance status per website.'}}</p><button @click="$emit('navigate','websites')">{{lang==='vi'?'Quản lý SSL':'Manage SSL'}}</button></article>
 </div>
 <div v-if="principal.role==='Admin'" class="dashboard-resources"><h3>{{lang==='vi'?'Tài nguyên máy chủ Windows':'Windows server resources'}}</h3><label>{{lang==='vi'?'Máy chủ':'Server'}}<select v-model="chosen"><option value="">—</option><option v-for="s in fleet||[]" :key="s.serverId" :value="s.serverId">{{s.serverId}}</option></select></label><div v-if="server"><p>{{host?.machineName??server.serverId}} · {{server.receivedUtc??'—'}}</p><p>{{lang==='vi'?'Đủ điều kiện cấp phát:':'Placement eligibility:'}} {{server.health?.eligible===true?(lang==='vi'?'Có':'Yes'):(server.health?.reasons?.join(', ')||'—')}}</p><div v-for="r in [{n:'CPU',v:host?.cpuPercent},{n:'RAM',v:ram}]" :key="r.n" class="resource-row"><span>{{r.n}}</span><progress v-if="Number.isFinite(r.v)" :value="r.v" max="100" :aria-label="r.n"></progress><span>{{Number.isFinite(r.v)?r.v+'%':'—'}}</span></div><div v-for="d in host?.disks||[]" :key="d.name" class="resource-row"><span>{{d.name}}</span><progress v-if="percentUsed(d.availableBytes,d.totalBytes)!==null" :value="percentUsed(d.availableBytes,d.totalBytes)" max="100" :aria-label="d.name"></progress><span>{{percentUsed(d.availableBytes,d.totalBytes)??'—'}}%</span></div></div></div>
 <div class="dashboard-note"><h3>MCP Connection</h3><p>{{lang==='vi'?'Đang thiết kế kết nối AI riêng của ESC. Chưa cấp endpoint/token MCP; không gửi khóa quản trị cho AI.':'ESC AI connection is planned. No MCP endpoint or token is available; never send admin credentials to AI.'}}</p></div>
 </section>`
};
