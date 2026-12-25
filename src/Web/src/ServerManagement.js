import { ref, computed, watch, onUnmounted } from 'vue';
import { isFresh, bytesLabel, alertReasonLabel } from './monitoring.js';
import { explain } from './feedback.js';
import { uptimeLabel, serviceStateLabel, gibLabel, diskRows, memoryPercent, serviceRows, availableActions, confirmationValid, commandStateLabel, auditPrefixes, filterAudit } from './serverManagementHelpers.js';

// Admin-only server management (Plesk "Tools & Settings" > server management). Reads fleet telemetry; the only write is a
// queued start/stop/restart of an allow-listed service, which the server refuses unless service control is enabled.
export default {
 props: ['token', 'lang', 'view'],
 emits: ['navigate'],
 setup(props) {
  const t=(vi,en)=>props.lang==='vi'?vi:en;
  const fleet=ref([]), selected=ref(''), error=ref(''), busy=ref(false), now=ref(Date.now());
  const catalog=ref([]), controlEnabled=ref(false), commands=ref([]);
  const alerts=ref([]), notify=ref(null), storage=ref({}), audit=ref([]);
  const auditPrefix=ref(''), auditOutcome=ref('');
  const pending=ref(null), typed=ref(''), reason=ref(''), notice=ref('');
  let generation=0, controller=null;
  const tabs=[['serverOverview',['Tổng quan','Overview']],['serverServices',['Dịch vụ','Services']],['serverTasks',['Tác vụ & sao lưu','Tasks & backup']],['serverLogs',['Nhật ký','Logs']],['serverNotify',['Thông báo','Notifications']]];
  const server=computed(()=>fleet.value.find(s=>s.serverId===selected.value)||null);
  const fresh=computed(()=>!!server.value&&isFresh(server.value.receivedUtc,now.value));
  const rows=computed(()=>serviceRows(server.value?.snapshot,catalog.value));
  const logs=computed(()=>filterAudit(audit.value,auditPrefix.value,auditOutcome.value));
  const timer=setInterval(()=>{now.value=Date.now();if(props.view==='serverServices'&&commands.value.some(c=>c.state==='queued'||c.state==='leased'))load(true);},4000);
  onUnmounted(()=>{generation++;controller?.abort();clearInterval(timer);});
  async function get(path,signal){
   const r=await fetch('/api/v1/admin/'+path,{headers:{Authorization:'Bearer '+props.token},cache:'no-store',signal});
   if(!r.ok)throw Error('HTTP '+r.status);
   return r.status===204?null:r.json();
  }
  async function load(quiet=false){
   if(!props.token||!props.view)return;
   const current=++generation;controller?.abort();controller=new AbortController();const {signal}=controller;
   if(!quiet){busy.value=true;error.value='';}
   try{
    const data=await get('servers/fleet',signal);if(current!==generation)return;
    fleet.value=data;
    if(!data.some(s=>s.serverId===selected.value))selected.value=data[0]?.serverId||'';
    const id=encodeURIComponent(selected.value);
    if(props.view==='serverServices'){
     const c=await get('server-services',signal);if(current!==generation)return;catalog.value=c.services;controlEnabled.value=c.controlEnabled;
     if(selected.value)commands.value=await get('servers/'+id+'/service-commands',signal);
    }
    if(props.view==='serverTasks'||props.view==='serverNotify'){const a=await get('alerts',signal);if(current===generation)alerts.value=a;}
    if(props.view==='serverTasks'&&selected.value){
     try{const s=await get('servers/'+id+'/backup-storage',signal);if(current===generation)storage.value={...storage.value,[selected.value]:s};}catch{if(current===generation)storage.value={...storage.value,[selected.value]:null};}
    }
    if(props.view==='serverNotify'){const n=await get('server-notifications',signal);if(current===generation)notify.value=n;}
    if(props.view==='serverLogs'){const l=await get('audit?limit=200',signal);if(current===generation)audit.value=l;}
   }catch(e){
    if(e.name==='AbortError'||current!==generation)return;
    const status=Number(/HTTP (\d+)/.exec(e.message)?.[1]);error.value=explain(status||'network',props.lang);
   }finally{if(current===generation)busy.value=false;}
  }
  watch(()=>[props.token,props.view],()=>{notice.value='';pending.value=null;load();},{immediate:true});
  watch(selected,()=>{if(props.view==='serverServices'||props.view==='serverTasks')load();});
  function ask(row,action){pending.value={service:row.name,display:row.display,action};typed.value='';reason.value='';}
  async function submit(){
   const p=pending.value;if(!p||!confirmationValid(p.service,typed.value)||busy.value)return;
   busy.value=true;error.value='';notice.value='';
   try{
    const r=await fetch('/api/v1/admin/servers/'+encodeURIComponent(selected.value)+'/service-commands',{method:'POST',headers:{Authorization:'Bearer '+props.token,'Content-Type':'application/json'},cache:'no-store',
     body:JSON.stringify({service:p.service,action:p.action,confirm:typed.value,reason:reason.value.trim()||null})});
    if(!r.ok)throw Error('HTTP '+r.status);
    pending.value=null;notice.value=t('Đã gửi yêu cầu. Agent sẽ thực hiện trong vài giây.','Request queued. The Agent will run it within seconds.');
   }catch(e){const status=Number(/HTTP (\d+)/.exec(e.message)?.[1]);error.value=explain(status||'network',props.lang);}
   finally{busy.value=false;}
   await load(true);
  }
  const reasonLabel=codes=>String(codes||'').split(',').filter(c=>/backup|ssl/.test(c)).map(c=>alertReasonLabel(c,props.lang)).join('; ');
  const openAlerts=computed(()=>alerts.value.filter(a=>!a.resolvedUtc));
  const taskAlerts=computed(()=>openAlerts.value.filter(a=>/backup|ssl/.test(String(a.reasonCodes||''))));
  const when=v=>v?new Date(v).toLocaleString(props.lang==='vi'?'vi-VN':'en-US'):'—';
  return {t,fleet,selected,error,busy,server,fresh,rows,logs,tabs,catalog,controlEnabled,commands,notify,storage,pending,typed,reason,notice,auditPrefix,auditOutcome,auditPrefixes,
   availableActions,confirmationValid,ask,submit,load,openAlerts,taskAlerts,reasonLabel,when,uptimeLabel,serviceStateLabel,gibLabel,bytesLabel,diskRows,memoryPercent,commandStateLabel,isFresh,now};
 },
 template:`<section class="panel server-mgmt" data-page="server-management">
 <h2>{{t('Quản lý máy chủ','Server management')}}</h2>
 <nav class="tabs" role="tablist" :aria-label="t('Quản lý máy chủ','Server management')"><button v-for="tab in tabs" :key="tab[0]" type="button" role="tab" :aria-selected="view===tab[0]" :class="{active:view===tab[0]}" @click="$emit('navigate',tab[0])">{{tab[1][lang==='vi'?0:1]}}</button></nav>
 <p v-if="error" role="alert" class="notice">{{error}}</p><p v-if="notice" role="status" class="notice success-notice">{{notice}}</p>
 <label v-if="fleet.length>1 && view!=='serverLogs' && view!=='serverNotify'">{{t('Máy chủ','Server')}}<select v-model="selected"><option v-for="s in fleet" :key="s.serverId" :value="s.serverId">{{s.serverId}}</option></select></label>
 <p v-if="!busy && !fleet.length && view!=='serverLogs' && view!=='serverNotify'" class="notice">{{t('Chưa có máy chủ Windows nào đăng ký.','No Windows server is registered yet.')}}</p>

 <div v-if="view==='serverOverview' && server" data-view="overview">
  <p class="status" :class="fresh&&server.health.eligible?'status-ok':'status-pending'" role="status"><span class="status-dot" aria-hidden="true"></span>{{fresh?t('Đang gửi dữ liệu','Reporting'):t('Dữ liệu cũ hoặc chưa có','Stale or no data')}} · {{server.health.eligible?t('Sẵn sàng nhận website','Eligible for new sites'):t('Chưa đủ điều kiện nhận website','Not eligible for new sites')}}</p>
  <div class="table-wrap"><table><tbody>
   <tr><th scope="row">{{t('Tên máy','Machine')}}</th><td>{{server.snapshot?.host?.machineName||'—'}} <small>({{server.serverId}})</small></td></tr>
   <tr><th scope="row">{{t('Thời gian hoạt động','Uptime')}}</th><td>{{fresh?uptimeLabel(server.snapshot?.uptimeSeconds,lang):'—'}}</td></tr>
   <tr><th scope="row">CPU</th><td>{{fresh&&server.snapshot?.host?.cpuPercent!=null?server.snapshot.host.cpuPercent+' %':'—'}}</td></tr>
   <tr><th scope="row">RAM</th><td>{{fresh&&memoryPercent(server.snapshot)!=null?memoryPercent(server.snapshot)+' % '+t('đã dùng','used'):'—'}}</td></tr>
   <tr><th scope="row">{{t('Cập nhật cuối','Last report')}}</th><td>{{when(server.receivedUtc)}}</td></tr>
   <tr><th scope="row">{{t('Website được giữ chỗ','Reserved sites')}}</th><td>{{server.reservedSites}}</td></tr>
  </tbody></table></div>
  <h3>{{t('Ổ đĩa','Disks')}}</h3>
  <div class="table-wrap"><table><thead><tr><th>{{t('Ổ','Drive')}}</th><th>{{t('Tổng','Total')}}</th><th>{{t('Còn trống','Free')}}</th><th>{{t('Đã dùng','Used')}}</th></tr></thead><tbody>
   <tr v-for="d in diskRows(server.snapshot)" :key="d.name"><td>{{d.name}}</td><td>{{gibLabel(d.total)}}</td><td>{{gibLabel(d.free)}}</td><td>{{d.usedPercent}} %</td></tr>
   <tr v-if="!diskRows(server.snapshot).length"><td colspan="4">—</td></tr></tbody></table></div>
  <h3>{{t('Dịch vụ chính','Key services')}}</h3>
  <ul class="service-list"><li v-for="r in rows" :key="r.name"><strong>{{r.display}}</strong> <code>{{r.name}}</code> — {{fresh?serviceStateLabel(r.state,lang):'—'}}</li></ul>
  <p><button type="button" @click="$emit('navigate','serverServices')">{{t('Quản lý dịch vụ','Manage services')}}</button> <button type="button" @click="$emit('navigate','monitoring')">{{t('Giám sát chi tiết','Detailed monitoring')}}</button></p>
 </div>

 <div v-if="view==='serverServices' && server" data-view="services">
  <p class="notice">{{controlEnabled?t('Điều khiển dịch vụ đang bật. Chỉ các dịch vụ trong danh sách cố định mới được khởi động/dừng/khởi động lại, và mọi thao tác đều được ghi nhật ký.','Service control is on. Only services on the fixed allow-list can be started, stopped or restarted, and every action is audited.'):t('Điều khiển dịch vụ đang tắt (mặc định): trang chỉ xem trạng thái. Quản trị hệ thống bật bằng ESC_PANEL_SERVICE_CONTROL=1 trên API và ESC_AGENT_SERVICE_CONTROL=1 trên Agent.','Service control is off (default): this page is read-only. A system administrator enables it with ESC_PANEL_SERVICE_CONTROL=1 on the API and ESC_AGENT_SERVICE_CONTROL=1 on the Agent.')}}</p>
  <p v-if="!fresh" class="notice">{{t('Dữ liệu từ Agent đã cũ, không thể điều khiển dịch vụ.','Agent data is stale, so services cannot be controlled.')}}</p>
  <div class="table-wrap"><table><thead><tr><th>{{t('Dịch vụ','Service')}}</th><th>{{t('Tên','Name')}}</th><th>{{t('Trạng thái','State')}}</th><th>{{t('Thao tác','Actions')}}</th></tr></thead><tbody>
   <tr v-for="r in rows" :key="r.name"><td>{{r.display}}</td><td><code>{{r.name}}</code></td><td>{{serviceStateLabel(r.state,lang)}}</td>
    <td><button v-for="a in availableActions(r,controlEnabled,fresh)" :key="a" type="button" :disabled="busy" @click="ask(r,a)">{{a==='start'?t('Khởi động','Start'):a==='stop'?t('Dừng','Stop'):t('Khởi động lại','Restart')}}</button><span v-if="!availableActions(r,controlEnabled,fresh).length">—</span></td></tr>
   <tr v-if="!rows.length"><td colspan="4">{{t('Agent chưa gửi danh sách dịch vụ. Cập nhật Agent lên bản mới.','The Agent has not reported services yet. Update the Agent.')}}</td></tr></tbody></table></div>
  <form v-if="pending" class="confirm-box" @submit.prevent="submit"><h3>{{t('Xác nhận','Confirm')}}: {{pending.action}} {{pending.display}}</h3>
   <p class="notice">{{pending.service==='W3SVC'?t('Khởi động lại IIS làm gián đoạn mọi website và có thể làm gián đoạn chính trang quản trị này trong vài giây.','Restarting IIS interrupts every website and may briefly interrupt this panel.'):t('Thao tác làm gián đoạn dịch vụ này trên máy chủ.','This interrupts the service on the server.')}}</p>
   <label>{{t('Gõ lại tên dịch vụ để xác nhận','Type the service name to confirm')}}: <code>{{pending.service}}</code><input v-model="typed" autocomplete="off" required></label>
   <label>{{t('Lý do (tùy chọn)','Reason (optional)')}}<input v-model="reason" maxlength="200"></label>
   <button :disabled="busy||!confirmationValid(pending.service,typed)">{{t('Thực hiện','Run')}}</button> <button type="button" @click="pending=null">{{t('Hủy','Cancel')}}</button></form>
  <h3>{{t('Yêu cầu gần đây','Recent requests')}}</h3>
  <div class="table-wrap"><table><thead><tr><th>{{t('Thời điểm','Time')}}</th><th>{{t('Dịch vụ','Service')}}</th><th>{{t('Thao tác','Action')}}</th><th>{{t('Kết quả','Result')}}</th></tr></thead><tbody>
   <tr v-for="c in commands" :key="c.commandId"><td>{{when(c.createdUtc)}}</td><td><code>{{c.service}}</code></td><td>{{c.action}}</td><td>{{commandStateLabel(c.state,lang)}}<span v-if="c.resultState"> · {{serviceStateLabel(c.resultState,lang)}}</span><span v-if="c.errorCode"> · <code>{{c.errorCode}}</code></span></td></tr>
   <tr v-if="!commands.length"><td colspan="4">—</td></tr></tbody></table></div>
 </div>

 <div v-if="view==='serverTasks' && server" data-view="tasks">
  <p class="notice">{{t('Trạng thái sao lưu và cảnh báo lịch. Danh sách Windows Task Scheduler của hệ điều hành chưa được hỗ trợ (Sắp có).','Backup status and schedule alerts. Listing the operating system Task Scheduler is not supported yet (Planned).')}}</p>
  <h3>{{t('Kho lưu trữ sao lưu của máy chủ','Server backup storage')}}</h3>
  <p v-if="storage[selected]">{{storage[selected].provider}} · {{storage[selected].bucket||'—'}} · {{storage[selected].enabled?t('Đang bật','Enabled'):t('Đang tắt','Disabled')}}</p>
  <p v-else>{{t('Chưa cấu hình kho lưu trữ từ xa.','No remote storage is configured.')}}</p>
  <h3>{{t('Cảnh báo sao lưu / SSL đang mở','Open backup / SSL alerts')}}</h3>
  <ul><li v-for="a in taskAlerts" :key="a.alertId">{{a.serverId}} — {{reasonLabel(a.reasonCodes)}} <small>{{when(a.openedUtc)}}</small></li><li v-if="!taskAlerts.length">{{t('Không có cảnh báo.','No alerts.')}}</li></ul>
  <p><button type="button" @click="$emit('navigate','backup')">{{t('Sao lưu & Phục hồi','Backup & Restore')}}</button> <button type="button" @click="$emit('navigate','migrations')">{{t('Migration Hosting','Hosting migration')}}</button> <button type="button" @click="$emit('navigate','recovery')">{{t('Khôi phục tác vụ','Job recovery')}}</button></p>
 </div>

 <div v-if="view==='serverLogs'" data-view="logs">
  <p class="notice">{{t('Nhật ký hoạt động của panel (200 sự kiện gần nhất). Không hiển thị nội dung yêu cầu hay mật khẩu.','Panel audit log (latest 200 events). Request bodies and secrets are never shown.')}}</p>
  <div class="fields"><label>{{t('Nhóm','Group')}}<select v-model="auditPrefix"><option v-for="p in auditPrefixes()" :key="p[0]" :value="p[0]">{{p[1]}}</option></select></label>
   <label>{{t('Kết quả','Outcome')}}<select v-model="auditOutcome"><option value="">{{t('Tất cả','All')}}</option><option value="success">success</option><option value="failure">failure</option><option value="denied">denied</option></select></label></div>
  <div class="table-wrap"><table><thead><tr><th>{{t('Thời điểm','Time')}}</th><th>{{t('Người thực hiện','Actor')}}</th><th>{{t('Hành động','Action')}}</th><th>{{t('Đối tượng','Target')}}</th><th>{{t('Kết quả','Outcome')}}</th></tr></thead><tbody>
   <tr v-for="e in logs" :key="e.eventId"><td>{{when(e.occurredUtc)}}</td><td><code>{{e.actorId}}</code></td><td>{{e.action}}</td><td>{{e.targetId||'—'}}</td><td>{{e.outcome}}</td></tr>
   <tr v-if="!logs.length"><td colspan="5">—</td></tr></tbody></table></div>
  <p><button type="button" @click="$emit('navigate','audit')">{{t('Mở nhật ký đầy đủ','Open full audit log')}}</button></p>
 </div>

 <div v-if="view==='serverNotify'" data-view="notify">
  <p class="notice">{{t('Cấu hình thông báo được đặt bằng biến môi trường trên máy chủ panel; trang này chỉ hiển thị trạng thái, không hiển thị mật khẩu SMTP.','Notifications are configured with environment settings on the panel server; this page only shows the status and never shows the SMTP password.')}}</p>
  <div class="table-wrap" v-if="notify"><table><tbody>
   <tr><th scope="row">{{t('Trung tâm cảnh báo','Alert center')}}</th><td>{{notify.alertCenter?t('Đang bật','On'):t('Đang tắt','Off')}}</td></tr>
   <tr><th scope="row">{{t('Gửi email cảnh báo','Alert email')}}</th><td>{{notify.email?t('Đang bật','On'):t('Đang tắt','Off')}}</td></tr>
   <tr><th scope="row">{{t('Người nhận','Recipient')}}</th><td>{{notify.recipient||'—'}}</td></tr>
   <tr><th scope="row">{{t('Cảnh báo đang mở','Open alerts')}}</th><td>{{openAlerts.length}}</td></tr></tbody></table></div>
  <p><button type="button" @click="$emit('navigate','alerts')">{{t('Trung tâm cảnh báo','Alert center')}}</button></p>
 </div>
 </section>`
};
