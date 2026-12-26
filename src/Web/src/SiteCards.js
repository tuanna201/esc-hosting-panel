import {stateLabel} from './feedback.js';
import {computed,ref,watch} from 'vue';
import {Globe,Folder,Database,Archive,ShieldCheck,Settings,ChartColumn,Clock,GitBranch,Cable,CornerUpRight} from 'lucide-vue-next';

const tools=[
 ['files',Folder,'Quản lý tệp','File Manager'],['databases',Database,'Cơ sở dữ liệu','Databases'],
 ['ssl',ShieldCheck,'SSL/TLS Manager'],['settings',Settings,'Hosting & PHP Settings'],
 ['domains',Globe,'Tên miền','Domains'],['backup',Archive,'Sao lưu','Backup Manager'],
 ['transfer',Cable,'FTP / SFTP'],['scheduled',Clock,'Tác vụ','Scheduled Tasks'],
 ['redirects',CornerUpRight,'Chuyển hướng','Redirects'],['protected',ShieldCheck,'Thư mục mật khẩu','Protected folders'],['github',GitBranch,'GitHub'],
 ['stats',ChartColumn,'Thống kê & lưu lượng','Statistics & Traffic']
];
export default {
 components:{Globe},
 props:['sites','lang','busy'],
 emits:['action'],
 setup(props){
  const query=ref(''),state=ref(''),active=ref(''),tool=ref('');
  const status=w=>w.deprovisionedUtc?'removed':w.leaseExpired?'expired':w.jobState;
  const states=computed(()=>[...new Set(props.sites.map(status))]);
  const visible=computed(()=>props.sites.filter(w=>(!state.value||status(w)===state.value)&&
   [w.hostname,w.siteName,w.serverId].some(v=>v?.toLowerCase().includes(query.value.trim().toLowerCase()))));
  watch(()=>props.sites,()=>{if(!states.value.includes(state.value))state.value='';});
  return {stateLabel,query,state,states,visible,active,tool,tools,status};
 },
 template:`<div class="site-catalog">
 <div class="site-filter"><input type="search" v-model="query" :placeholder="lang==='vi'?'Tìm tên miền, website hoặc máy chủ':'Search domains, websites or servers'" :aria-label="lang==='vi'?'Tìm website':'Find websites'">
 <select v-model="state" :aria-label="lang==='vi'?'Trạng thái':'Status'"><option value="">{{lang==='vi'?'Tất cả trạng thái':'All states'}}</option><option v-for="s in states" :key="s" :value="s">{{stateLabel(s,lang)}}</option></select>
 <span role="status">{{visible.length}} / {{sites.length}} websites</span></div>
 <p v-if="!visible.length">{{lang==='vi'?'Không có website phù hợp.':'No matching websites.'}}</p>
 <article v-for="w in visible" :key="w.siteId" class="domain-card">
 <div class="domain-heading"><Globe :size="27"/><div><h3>{{w.hostname}}</h3><small>{{w.siteName}} · {{w.serverId}} · Port {{w.port}}</small></div>
 <span :class="{done:status(w)==='succeeded'}">{{lang==='vi'?'Tác vụ':'Job'}} · {{stateLabel(status(w),lang)}}</span></div>
 <details :open="sites.length<=5 || visible.length===1 || active===w.siteId">
 <summary>{{lang==='vi'?'Công cụ quản trị':'Management tools'}}</summary>
 <div class="domain-tools" v-if="!w.deprovisionedUtc">
 <button v-for="[id,icon,vi,en] in tools" :key="id" :data-tool="id"
 :disabled="busy || (['settings','ssl'].includes(id)&&w.jobState!=='succeeded')"
 :class="{chosen:active===w.siteId&&tool===id}"
 @click="active=w.siteId;tool=id==='domains'?'domain':id;$emit('action',id,w.siteId)">
 <component :is="icon" :size="20"/>{{lang==='vi'?vi:en||vi}}
 </button></div>
 <slot name="controls" :w="w" :activate="id=>{active=w.siteId;tool=id}"/>
 <template v-if="active===w.siteId">
 <slot :w="w" :tool="tool"/>
 </template></details></article></div>`
};
