import UsagePanel from './UsagePanel.js';
import {computed,onUnmounted,ref,watch} from 'vue';
import {errorMessage,formatBytes,listLogs,readLog,splitLines} from './webLogs.js';
// Customer "Statistics & Logs" page. Statistics reuse the per-subscription usage API; logs read the website's own IIS access logs through a read-only Agent operation.
export default {
 components:{UsagePanel},
 props:{tenant:String,token:String,subscriptions:Array,websites:Array,lang:String},
 setup(props){
  const tab=ref('stats'),site=ref(''),files=ref(null),current=ref(''),page=ref(null),busy=ref(false),error=ref(''),filter=ref('');
  let controller=null;
  const t=(vi,en)=>props.lang==='vi'?vi:en;
  const sites=computed(()=>props.websites||[]);
  const lines=computed(()=>{
   const all=splitLines(page.value?.text),needle=filter.value.trim().toLocaleLowerCase();
   return needle?all.filter(l=>l.toLocaleLowerCase().includes(needle)):all;
  });
  function begin(){controller?.abort();controller=new AbortController();return controller.signal;}
  async function run(work){
   const signal=begin();busy.value=true;error.value='';
   try{await work(signal);}
   catch(e){if(e?.name!=='AbortError')error.value=errorMessage(e?.code,props.lang);}
   finally{if(!signal.aborted)busy.value=false;}
  }
  const base=()=>({token:props.token,tenant:props.tenant,siteId:site.value});
  function loadFiles(){return run(async signal=>{files.value=null;current.value='';page.value=null;files.value=await listLogs({...base(),signal});});}
  function open(name,range='tail'){return run(async signal=>{current.value=name;page.value=await readLog({...base(),name,range,signal});});}
  const newest=()=>open(current.value,'tail');
  const older=()=>open(current.value,'before:'+page.value.start);
  const newer=()=>open(current.value,'from:'+page.value.end);
  function back(){controller?.abort();busy.value=false;current.value='';page.value=null;error.value='';}
  watch(site,()=>{controller?.abort();busy.value=false;files.value=null;current.value='';page.value=null;error.value='';});
  watch(tab,v=>{if(v==='logs'&&!site.value&&sites.value.length===1)site.value=sites.value[0].siteId;});
  onUnmounted(()=>controller?.abort());
  return {tab,site,sites,files,current,page,busy,error,filter,lines,t,loadFiles,open,newest,older,newer,back,formatBytes};
 },
 template:`<section class="stats-logs" data-page="stats">
 <div class="actions" role="tablist"><button type="button" role="tab" data-tab="stats" :aria-selected="tab==='stats'" :class="{language:tab!=='stats'}" @click="tab='stats'">{{lang==='vi'?'Thống kê':'Statistics'}}</button><button type="button" role="tab" data-tab="logs" :aria-selected="tab==='logs'" :class="{language:tab!=='logs'}" @click="tab='logs'">{{lang==='vi'?'Nhật ký':'Logs'}}</button></div>
 <div v-if="tab==='stats'" role="tabpanel">
  <p v-if="!tenant" class="notice">{{lang==='vi'?'Chưa có tài khoản hosting được chọn.':'No hosting account selected.'}}</p>
  <UsagePanel v-else :token="token" :tenant="tenant" :subscriptions="subscriptions||[]" :lang="lang" detailed/>
  <h3>{{lang==='vi'?'Website trong gói':'Websites in plan'}}</h3>
  <p v-if="!(websites||[]).length" class="notice">{{lang==='vi'?'Chưa có website.':'No websites yet.'}}</p>
  <ul v-else><li v-for="w in websites" :key="w.siteId">{{w.hostname}} · {{w.siteName}}</li></ul>
 </div>
 <div v-else role="tabpanel" data-role="web-logs">
  <p class="notice">{{t('Nhật ký truy cập IIS của từng website (chỉ đọc, chỉ website của bạn). Mỗi trang hiển thị tối đa 128 KB; dùng “Cũ hơn/Mới hơn” để xem tiếp.','IIS access logs of each website (read-only, only your own websites). Each page shows up to 128 KB; use “Older/Newer” to keep reading.')}}</p>
  <p v-if="!tenant" class="notice">{{t('Chưa có tài khoản hosting được chọn.','No hosting account selected.')}}</p>
  <p v-else-if="!sites.length" class="notice" data-role="logs-empty">{{t('Chưa có website.','No websites yet.')}}</p>
  <template v-else>
   <label>Website<select v-model="site" data-field="log-site"><option value="">—</option><option v-for="w in sites" :key="w.siteId" :value="w.siteId">{{w.hostname}} · {{w.siteName}}</option></select></label>
   <div class="actions"><button type="button" data-action="load-logs" :disabled="!site||busy" @click="loadFiles">{{t('Tải danh sách nhật ký','Load log files')}}</button><button v-if="current" type="button" class="language" data-action="logs-back" @click="back">{{t('Danh sách file','File list')}}</button></div>
   <p v-if="busy" role="status" data-role="logs-busy">{{t('Đang đọc nhật ký…','Reading the log…')}}</p>
   <p v-if="error" role="alert" data-role="logs-error">{{error}}</p>
   <div v-if="files && !current" class="table-wrap" data-role="logs-files">
    <p v-if="!files.length" class="notice">{{t('Chưa có file nhật ký.','No log files yet.')}}</p>
    <table v-else><thead><tr><th>{{t('File','File')}}</th><th>{{t('Cập nhật','Updated')}}</th><th>{{t('Dung lượng','Size')}}</th><th></th></tr></thead>
     <tbody><tr v-for="f in files" :key="f.name"><td><code>{{f.name}}</code></td><td>{{new Date(f.modifiedUtc).toLocaleString(lang==='vi'?'vi-VN':'en-US')}}</td><td>{{formatBytes(f.size)}}</td><td><button type="button" class="linklike" data-action="open-log" :disabled="busy" @click="open(f.name)">{{t('Xem','View')}}</button></td></tr></tbody></table>
   </div>
   <div v-if="current && page" data-role="logs-viewer">
    <h3><code>{{current}}</code> · {{formatBytes(page.size)}}</h3>
    <div class="actions"><button type="button" class="language" data-action="logs-older" :disabled="busy||!page.hasOlder" @click="older">{{t('Cũ hơn','Older')}}</button><button type="button" class="language" data-action="logs-newer" :disabled="busy||!page.hasNewer" @click="newer">{{t('Mới hơn','Newer')}}</button><button type="button" class="language" data-action="logs-newest" :disabled="busy" @click="newest">{{t('Mới nhất','Latest')}}</button></div>
    <label>{{t('Lọc dòng đang hiển thị','Filter the lines shown')}}<input v-model="filter" type="search" maxlength="128" data-field="log-filter"></label>
    <p class="notice" data-role="logs-range">{{t('Byte','Bytes')}} {{page.start}}–{{page.end}} / {{page.size}} · {{lines.length}} {{t('dòng','lines')}}</p>
    <pre class="web-log-text" data-role="logs-text" tabindex="0">{{lines.join('\\n')}}</pre>
   </div>
  </template>
 </div>
</section>`
};
