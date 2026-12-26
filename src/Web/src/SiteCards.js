import {stateLabel} from './feedback.js';
import {computed,ref,watch} from 'vue';
import {Globe,Folder,Database,Archive,ShieldCheck,Settings,ChartColumn,Clock,GitBranch,Cable,CornerUpRight,Lock} from 'lucide-vue-next';
import ToolTiles from './ToolTiles.js';
import {pageOf} from './pleskPage.js';

export const tools=[
 ['files',Folder,'Quản lý tệp','File Manager'],['databases',Database,'Cơ sở dữ liệu','Databases'],
 ['ssl',ShieldCheck,'SSL/TLS Manager'],['settings',Settings,'Hosting & PHP Settings'],
 ['domains',Globe,'Tên miền','Domains'],['backup',Archive,'Sao lưu','Backup Manager'],
 ['transfer',Cable,'FTP / SFTP'],['scheduled',Clock,'Tác vụ','Scheduled Tasks'],
 ['redirects',CornerUpRight,'Chuyển hướng','Redirects'],['protected',Lock,'Thư mục mật khẩu','Protected folders'],['github',GitBranch,'GitHub'],
 ['stats',ChartColumn,'Thống kê & lưu lượng','Statistics & Traffic']
];
// Pure helpers (unit-tested). The status of a website is the state of its latest job unless it was removed or its lease expired.
export const siteStatus=w=>w.deprovisionedUtc?'removed':w.leaseExpired?'expired':w.jobState;
export function filterSites(sites,query,state){
 const q=String(query||'').trim().toLowerCase();
 return (sites||[]).filter(w=>(!state||siteStatus(w)===state)&&(!q||[w.hostname,w.siteName,w.serverId].some(v=>String(v||'').toLowerCase().includes(q))));
}
export const needsReadyJob=id=>['settings','ssl'].includes(id);
export default {
 components:{Globe,ToolTiles},
 props:['sites','lang','busy'],
 emits:['action'],
 setup(props){
  const query=ref(''),state=ref(''),active=ref(''),tool=ref(''),size=ref(25),pageNo=ref(0);
  const states=computed(()=>[...new Set(props.sites.map(siteStatus))]);
  const filtered=computed(()=>filterSites(props.sites,query.value,state.value));
  const view=computed(()=>pageOf(filtered.value,size.value,pageNo.value));
  const visible=computed(()=>view.value.rows);
  watch(()=>props.sites,()=>{if(!states.value.includes(state.value))state.value='';});
  const pick=(w,id)=>{active.value=w.siteId;tool.value=id==='domains'?'domain':id;return id;};
  const disabledFor=w=>tools.filter(([id])=>needsReadyJob(id)&&w.jobState!=='succeeded').map(([id])=>id);
  return {stateLabel,query,state,states,filtered,visible,view,size,pageNo,active,tool,tools,status:siteStatus,pick,disabledFor};
 },
 template:`<div class="site-catalog plesk-sites">
 <div class="plesk-toolbar site-filter" role="search"><input type="search" v-model="query" maxlength="64" @input="pageNo=0" :placeholder="lang==='vi'?'Tìm tên miền, website hoặc máy chủ':'Search domains, websites or servers'" :aria-label="lang==='vi'?'Tìm website':'Find websites'">
 <select v-model="state" @change="pageNo=0" :aria-label="lang==='vi'?'Trạng thái':'Status'"><option value="">{{lang==='vi'?'Tất cả trạng thái':'All states'}}</option><option v-for="s in states" :key="s" :value="s">{{stateLabel(s,lang)}}</option></select>
 <span role="status" class="plesk-total">{{lang==='vi'?'Tổng cộng':'Total'}} {{filtered.length}} / {{sites.length}} websites</span></div>
 <p v-if="!filtered.length">{{lang==='vi'?'Không có website phù hợp.':'No matching websites.'}}</p>
 <article v-for="w in visible" :key="w.siteId" class="domain-card plesk-site" :data-site="w.siteId">
 <div class="domain-heading"><Globe :size="27"/><div><h3>{{w.hostname}}</h3><small>{{w.siteName}} · {{w.serverId}} · Port {{w.port}}</small></div>
 <span class="plesk-state-chip" :class="{done:status(w)==='succeeded'}"><span class="plesk-state" :class="status(w)==='succeeded'?'on':'off'" aria-hidden="true">{{status(w)==='succeeded'?'✓':'!'}}</span>{{lang==='vi'?'Tác vụ':'Job'}} · {{stateLabel(status(w),lang)}}</span></div>
 <details :open="sites.length<=5 || filtered.length===1 || active===w.siteId">
 <summary>{{lang==='vi'?'Công cụ quản trị':'Management tools'}}</summary>
 <div class="plesk-detail plesk-site-body">
 <div class="plesk-main">
 <ToolTiles v-if="!w.deprovisionedUtc" :tools="tools" :lang="lang" :busy="busy" :disabled-ids="disabledFor(w)" :chosen-id="active===w.siteId?(tool==='domain'?'domains':tool):''" @pick="id=>$emit('action',pick(w,id),w.siteId)"/>
 <slot name="controls" :w="w" :activate="id=>{active=w.siteId;tool=id}"/>
 </div>
 <aside class="plesk-side onboarding-step"><h3>{{lang==='vi'?'Thông tin website':'Website info'}}</h3><dl>
 <dt>{{lang==='vi'?'Tên miền':'Domain'}}</dt><dd>{{w.hostname}}</dd>
 <dt>Website</dt><dd>{{w.siteName}}</dd>
 <dt>{{lang==='vi'?'Máy chủ':'Server'}}</dt><dd>{{w.serverId||'—'}}</dd>
 <dt>Port</dt><dd>{{w.port}}</dd>
 <dt>{{lang==='vi'?'Trạng thái':'Status'}}</dt><dd>{{stateLabel(status(w),lang)}}</dd></dl></aside></div>
 <template v-if="active===w.siteId">
 <slot :w="w" :tool="tool"/>
 </template></details></article>
 <div v-if="filtered.length>10" class="domain-pagination"><label>{{lang==='vi'?'Số mục mỗi trang':'Items per page'}}<select v-model="size" @change="pageNo=0"><option :value="10">10</option><option :value="25">25</option><option :value="100">100</option><option value="all">{{lang==='vi'?'Tất cả':'All'}}</option></select></label>
 <button type="button" class="language" :disabled="view.page===0" @click="pageNo=view.page-1">{{lang==='vi'?'Trước':'Previous'}}</button><span>{{view.page+1}}/{{view.pageCount}}</span><button type="button" class="language" :disabled="view.page+1>=view.pageCount" @click="pageNo=view.page+1">{{lang==='vi'?'Sau':'Next'}}</button></div></div>`
};
