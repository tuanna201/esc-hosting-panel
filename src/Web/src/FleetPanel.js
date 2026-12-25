import {explain,stateLabel} from './feedback.js';
import { ref, watch, computed, onUnmounted } from 'vue';
import {percentUsed} from './panelNavigation.js';
import {isFresh,bytesLabel,rateLabel,historyDiskUsed,alertReasonLabel} from './monitoring.js';
export default {
 props: ['token','lang','view'],
 setup(props) {
  const fleet=ref([]), selected=ref(''), history=ref([]), hours=ref(24), error=ref(''), busy=ref(false);
  const alerts=ref([]), now=ref(Date.now()), alertFilter=ref('open');
  const query=ref(''), order=ref('workingSetBytes'), alertServer=ref('');
  const alertServers=computed(()=>[...new Set(alerts.value.map(a=>a.serverId))].sort());
  const visibleAlerts=computed(()=>alerts.value.filter(a=>{
   if(alertServer.value && a.serverId!==alertServer.value)return false;
   if(alertFilter.value==='unread')return !a.resolvedUtc && !a.acknowledgedUtc;
   if(alertFilter.value==='resolved')return !!a.resolvedUtc;
   return alertFilter.value==='all'||!a.resolvedUtc;
  }));
  const tick=setInterval(()=>{now.value=Date.now();load('poll');},30000);
  const selectedServer=computed(()=>fleet.value.find(s=>s.serverId===selected.value));
  const fresh=computed(()=>isFresh(selectedServer.value?.receivedUtc,now.value));
  const processRows=computed(()=>fresh.value?selectedServer.value?.snapshot?.processes:null);
  const matches=computed(()=>{
   const term=query.value.trim().toLowerCase();
   return (processRows.value||[]).filter(p=>p.name.toLowerCase().includes(term)||String(p.pid).includes(term))
    .sort((a,b)=>order.value==='name'?a.name.localeCompare(b.name):order.value==='pid'?a.pid-b.pid:b[order.value]-a[order.value]);
  });
  const network=computed(()=>fresh.value?selectedServer.value?.snapshot?.network:null);
  const group=ref('default'), maintenance=ref(true), maxSites=ref(100), diskGiB=ref(5), cpu=ref(85), ram=ref(90);
  let generation=0;
  watch(()=>props.token,()=>{generation++;fleet.value=[];history.value=[];alerts.value=[];selected.value='';error.value='';busy.value=false;load();},{immediate:true});
  onUnmounted(()=>{generation++;clearInterval(tick);});
  const recent=computed(()=>history.value.slice(-60));
  async function request(path,options={}) {
   const r=await fetch('/api/v1/admin/'+(path.startsWith('alerts')?path:'servers/'+path),{...options,headers:{Authorization:'Bearer '+props.token,'Content-Type':'application/json'},cache:'no-store'});
   if(!r.ok)throw Error('HTTP '+r.status); return r.status===204?null:r.json();
  }
  async function load(action='fleet') {
   if(busy.value||!props.token)return;
   busy.value=true;error.value='';const current=++generation;
   try {
    if(action.startsWith('ack:'))await request('alerts/'+encodeURIComponent(action.slice(4))+'/acknowledge',{method:'POST'});
    if(action==='save')await request(encodeURIComponent(selected.value)+'/placement-policy',{method:'PUT',body:JSON.stringify({group:group.value,maintenance:maintenance.value,maxSites:Number(maxSites.value),minFreeDiskBytes:Math.ceil(Number(diskGiB.value)*1073741824),maxCpuPercent:Number(cpu.value),maxMemoryPercent:Number(ram.value)})});
    if(props.view!=='alerts'){
    const data=await request('fleet');if(current!==generation)return;fleet.value=data;
    if(selected.value&&!data.some(s=>s.serverId===selected.value)){selected.value='';history.value=[];}
    if(!selected.value&&data.length===1) applySelection(data[0]);
    }
    if(props.view==='processes')return;
    const alertData=await request('alerts');if(current!==generation)return;alerts.value=alertData;
    if(props.view!=='alerts'&&selected.value&&action!=='poll'){const h=await request(encodeURIComponent(selected.value)+'/history?hours='+Number(hours.value));if(current===generation)history.value=h;}
   }catch(e){if(current===generation)error.value=explain(e,props.lang);}finally{if(current===generation)busy.value=false;}
  }
  function applySelection(s){selected.value=s.serverId;history.value=[];group.value=s.policy?.group||'default';maintenance.value=s.policy?.maintenance??true;maxSites.value=s.policy?.maxSites||100;diskGiB.value=(s.policy?.minFreeDiskBytes??5368709120)/1073741824;cpu.value=s.policy?.maxCpuPercent||85;ram.value=s.policy?.maxMemoryPercent||90;}
  function select(s){applySelection(s);load();}
  return {stateLabel,query,order,matches,alertServer,alertServers,selectedServer,fresh,processRows,network,bytesLabel,rateLabel,alertReasonLabel,visibleAlerts,alertFilter,historyDiskUsed,recent,percentUsed,alerts,fleet,selected,history,hours,error,busy,group,maintenance,maxSites,diskGiB,cpu,ram,load,select};
 },
 template:`<section class="panel"><h2 v-if="view==='monitoring'">{{lang==='vi'?'Sức khỏe & năng lực máy chủ':'Server health & capacity'}}</h2>
 <button :disabled="busy" @click="load()">{{lang==='vi'?'Làm mới':'Refresh'}}</button><p v-if="error" role="alert">{{error}}</p>
 <div v-if="view!=='alerts'" class="table-wrap"><table><thead><tr><th>Server</th><th>{{lang==='vi'?'Nhóm':'Group'}}</th><th>Sites</th><th>CPU</th><th>{{lang==='vi'?'Nhận metrics':'Metrics received'}}</th><th>{{lang==='vi'?'Tiếp nhận website mới':'New website placement'}}</th></tr></thead>
 <tbody><tr v-for="s in fleet" :key="s.serverId"><td><button :disabled="busy" @click="select(s)">{{s.serverId}}</button></td><td>{{s.policy?.group||'—'}}</td><td>{{s.reservedSites}} / {{s.policy?.maxSites||'—'}}</td><td>{{s.snapshot?.host?.cpuPercent??'—'}}%</td><td>{{s.receivedUtc?new Date(s.receivedUtc).toLocaleString():'—'}}</td><td>{{s.health.eligible?(lang==='vi'?'Sẵn sàng':'Ready'):s.health.reasons.join(', ')}}</td></tr></tbody></table></div>
 <template v-if="view!=='processes'">
 <h3>{{lang==='vi'?'Trung tâm cảnh báo':'Alert Center'}}</h3>
 <p>{{lang==='vi'?'Tự cập nhật mỗi 30 giây. Email chỉ gửi khi Admin cấu hình SMTP. Cảnh báo SSL, backup và quota là tổng hợp bản ghi theo máy chủ, không xác minh trực tiếp IIS.':'Refreshes every 30 seconds. Email requires configured SMTP. Site SSL, backup and quota alerts are server-level record summaries, not live IIS verification.'}}</p>
 <div class="fields"><label>{{lang==='vi'?'Máy chủ':'Server'}}<select v-model="alertServer"><option value="">{{lang==='vi'?'Tất cả':'All'}}</option><option v-for="id in alertServers" :key="id">{{id}}</option></select></label>
 <label>{{lang==='vi'?'Lọc thông báo':'Filter notifications'}} <select v-model="alertFilter"><option value="unread">{{lang==='vi'?'Chưa xác nhận':'Unacknowledged'}}</option><option value="open">{{lang==='vi'?'Đang mở':'Open'}}</option><option value="resolved">{{lang==='vi'?'Đã kết thúc':'Resolved'}}</option><option value="all">{{lang==='vi'?'Tất cả':'All'}}</option></select></label>
 </div><p v-if="!busy&&!error&&!visibleAlerts.length">{{lang==='vi'?'Không có cảnh báo phù hợp.':'No matching alerts.'}}</p>
 <div class="table-wrap"><table><thead><tr><th>Server</th><th>{{lang==='vi'?'Nguyên nhân':'Reasons'}}</th><th>{{lang==='vi'?'Trạng thái':'State'}}</th><th>Email</th><th></th></tr></thead><tbody><tr v-for="a in visibleAlerts" :key="a.alertId"><td>{{a.serverId}}</td><td>{{a.reasonCodes.split(',').map(c=>alertReasonLabel(c,lang)).join(' · ')}}</td><td>{{stateLabel(a.resolvedUtc?'resolved':a.acknowledgedUtc?'acknowledged':'open',lang)}}</td><td>{{stateLabel(a.emailState,lang)}}</td><td><button v-if="!a.acknowledgedUtc&&!a.resolvedUtc" :disabled="busy" @click="load('ack:'+a.alertId)">{{lang==='vi'?'Đã xem':'Acknowledge'}}</button></td></tr></tbody></table></div>
 </template>
 <div v-if="selected"><h3>{{selected}}</h3>
 <p role="status">{{fresh?(lang==='vi'?'Telemetry mới (≤120 giây)':'Fresh telemetry (≤120 sec)'):(lang==='vi'?'Telemetry cũ / chưa nhận; ẩn số liệu tiến trình và mạng.':'Stale / missing telemetry; process and network values hidden.')}}</p>
 <h3>{{lang==='vi'?'Danh sách tiến trình':'Process List'}}</h3>
 <p>{{lang==='vi'?'Tối đa 40 tiến trình đọc được, xếp theo RAM vật lý đang sử dụng. CPU là tổng thời gian CPU kể từ lúc tiến trình bắt đầu, không phải %. Chỉ đọc; không có lệnh dừng.':'Up to 40 readable processes, sorted by working set. CPU is cumulative CPU time since process start, not %. Read-only; no termination action.'}}</p>
 <div class="fields">
 <label>{{lang==='vi'?'Tên tiến trình hoặc PID':'Process name or PID'}}<input type="search" v-model="query"></label>
 <label>{{lang==='vi'?'Sắp xếp theo':'Sort by'}}<select v-model="order"><option value="workingSetBytes">RAM ↓</option><option value="cpuSeconds">CPU (s) ↓</option><option value="pid">PID ↑</option><option value="name">A–Z</option></select></label>
 </div>
 <p v-if="processRows?.length" role="status">{{matches.length}} / {{processRows.length}}</p>
 <p v-if="!processRows?.length">{{lang==='vi'?'Không có dữ liệu tiến trình; kiểm tra phiên bản Agent / thời điểm nhận.':'No process data; check agent version / receipt time.'}}</p>
 <div v-else class="table-wrap" tabindex="0" :aria-label="lang==='vi'?'Bảng tiến trình':'Process table'" style="max-height:24rem;overflow:auto"><table><thead><tr><th>PID</th><th>{{lang==='vi'?'Tiến trình':'Process'}}</th><th>RAM</th><th>CPU (s)</th></tr></thead><tbody><tr v-for="p in matches" :key="p.pid"><td>{{p.pid}}</td><td>{{p.name}}</td><td>{{bytesLabel(p.workingSetBytes)}}</td><td>{{p.cpuSeconds.toFixed(1)}}</td></tr></tbody></table></div>
 <template v-if="view!=='processes'">
 <h3>{{lang==='vi'?'Lưu lượng mạng':'Network I/O'}}</h3><p>{{lang==='vi'?'Bộ đếm tích lũy trên giao diện mạng đang hoạt động (không gồm loopback/tunnel); không phải quota băng thông. Tốc độ là mẫu đo khoảng 1 giây của Agent, không phải trung bình cả kỳ. Có thể reset khi khởi động lại/thay đổi interface.':'Cumulative counters on active interfaces (excluding loopback/tunnel); not bandwidth quota. Rates are sampled over about one second on the Agent. May reset on restart/interface changes.'}}</p>
 <p v-if="network"><strong>RX {{rateLabel(network.receivedBytesPerSecond)}} · TX {{rateLabel(network.sentBytesPerSecond)}}</strong></p><p v-if="network">RX {{bytesLabel(network.receivedBytes)}} · TX {{bytesLabel(network.sentBytes)}} · {{network.interfaceCount}} interfaces</p><p v-else>—</p>
 <h3>{{lang==='vi'?'Chính sách máy chủ':'Server policy'}}</h3><form @submit.prevent="load('save')"><div class="fields">
 <label>{{lang==='vi'?'Nhóm':'Group'}}<input v-model="group" maxlength="64" pattern="[A-Za-z0-9_.-]+" required></label>
 <label>Max sites<input v-model.number="maxSites" type="number" min="1" max="100000" required></label>
 <label>{{lang==='vi'?'Ổ đĩa trống tối thiểu (GiB)':'Minimum free disk (GiB)'}}<input v-model.number="diskGiB" type="number" min="0" step="0.1" required></label>
 <label>Max CPU %<input v-model.number="cpu" type="number" min="1" max="100" required></label><label>Max RAM %<input v-model.number="ram" type="number" min="1" max="100" required></label></div>
 <label><input v-model="maintenance" type="checkbox">{{lang==='vi'?'Bảo trì: ngừng tiếp nhận website mới':'Maintenance: pause new website placement'}}</label>
 <button :disabled="busy">{{lang==='vi'?'Lưu chính sách':'Save policy'}}</button></form>
 <h3>{{lang==='vi'?'Lịch sử giám sát':'Monitoring history'}}</h3><label>{{lang==='vi'?'Số giờ':'Hours'}}<select v-model.number="hours" :disabled="busy" @change="load()"><option :value="1">1</option><option :value="24">24</option><option :value="168">168</option></select></label>
 <p>{{lang==='vi'?'Mỗi phút một mẫu, lưu 7 ngày.':'One sample per minute, retained for 7 days.'}}</p>
 <p v-if="!busy && !history.length">{{lang==='vi'?'Chưa có mẫu telemetry.':'No telemetry samples.'}}</p><div v-if="recent.length"><p>{{lang==='vi'?'CPU – tối đa 60 mẫu gần nhất trả về (xem bảng để biết giờ UTC)':'CPU – up to 60 most recent returned samples (UTC in table)'}}</p><div class="history-chart" aria-hidden="true"><div v-for="h in recent" :key="h.receivedUtc" class="history-column" :title="h.receivedUtc+' · '+(h.snapshot?.host?.cpuPercent??'—')"><span v-if="Number.isFinite(h.snapshot?.host?.cpuPercent)" :style="{height:Math.max(0,Math.min(100,h.snapshot.host.cpuPercent))+'%'}"></span></div></div><p>{{lang==='vi'?'RAM – cùng các mẫu telemetry':'RAM – same telemetry samples'}}</p><div class="history-chart" aria-hidden="true"><div v-for="h in recent" :key="h.receivedUtc" class="history-column"><span v-if="percentUsed(h.snapshot?.host?.memory?.availableBytes,h.snapshot?.host?.memory?.totalBytes)!==null" :style="{height:percentUsed(h.snapshot.host.memory.availableBytes,h.snapshot.host.memory.totalBytes)+'%'}"></span></div></div><p>{{lang==='vi'?'Disk – tổng dung lượng ổ cố định đã dùng':'Disk – aggregate fixed disk usage'}}</p><div class="history-chart" aria-hidden="true"><div v-for="h in recent" :key="h.receivedUtc" class="history-column"><span v-if="historyDiskUsed(h.snapshot?.host)!==null" :style="{height:historyDiskUsed(h.snapshot.host)+'%'}"></span></div></div></div><div class="table-wrap" style="max-height:24rem;overflow:auto"><table><thead><tr><th>UTC</th><th>CPU %</th><th>RAM %</th><th>Disk %</th><th>RX / TX (MiB)</th><th>Services</th></tr></thead><tbody><tr v-for="h in history" :key="h.receivedUtc"><td>{{h.receivedUtc}}</td><td>{{h.snapshot.host.cpuPercent??'—'}}</td><td>{{h.snapshot.host.memory?(percentUsed(h.snapshot.host.memory.availableBytes,h.snapshot.host.memory.totalBytes)??'—'):'—'}}</td><td>{{historyDiskUsed(h.snapshot.host)??'—'}}</td><td>{{bytesLabel(h.snapshot.network?.receivedBytes)}} / {{bytesLabel(h.snapshot.network?.sentBytes)}}</td><td>{{h.snapshot.services.map(s=>s.name+': '+s.state).join(', ')}}</td></tr></tbody></table></div></template></div></section>`
};
