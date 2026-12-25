import { createApp, ref, watch, computed } from 'vue';
import './style.css';

const messages = {
  vi: { subtitle:'Bản thử nghiệm · Chỉ chạy cục bộ', health:'Trạng thái API', key:'Khóa thử nghiệm', metrics:'Tài nguyên máy API', load:'Đọc CPU, RAM, ổ đĩa và dịch vụ', memory:'RAM khả dụng / tổng', disk:'Ổ đĩa khả dụng / tổng', login:'Đăng nhập thử nghiệm', username:'Tên đăng nhập', password:'Mật khẩu', signin:'Đăng nhập', signout:'Đăng xuất', session:'Phiên hiện tại', jobs:'Công việc website', tenant:'Tenant', server:'Máy chủ', platform:'Nền tảng', name:'Tên website', host:'Tên miền', port:'Cổng', check:'Kiểm tra dữ liệu', enqueue:'Đưa vào hàng đợi', refresh:'Đọc danh sách', warning:'Công việc đang chờ không có nghĩa website đã được tạo. Agent chưa thực thi IIS.', failure:'Không thực hiện được yêu cầu', noJobs:'Chưa có công việc.',agentMetrics:'Tài nguyên agent',loadAgent:'Đọc tài nguyên agent',received:'Nhận lúc',expired:'Lease hết hạn — cần kiểm tra' },
  en: { subtitle:'Alpha · Local use only', health:'API status', key:'Development key', metrics:'API host resources', load:'Read CPU, RAM, disks and services', memory:'Available / total RAM', disk:'Available / total disk', login:'Experimental sign in', username:'Username', password:'Password', signin:'Sign in', signout:'Sign out', session:'Current session', jobs:'Website jobs', tenant:'Tenant', server:'Server', platform:'Platform', name:'Site name', host:'Hostname', port:'Port', check:'Validate input', enqueue:'Queue job', refresh:'Load jobs', warning:'A queued job does not mean a website was created. IIS execution is not enabled.', failure:'Request failed', noJobs:'No jobs yet.',agentMetrics:'Agent resources',loadAgent:'Read agent resources',received:'Received at',expired:'Lease expired — review required' }
};

const x = {
  vi: { home:'Trang chủ', customers:'Khách hàng', sites:'Website', hostingSvc:'Dịch vụ lưu trữ', customersDesc:'Đây là nơi bạn quản lý các tài khoản khách hàng dịch vụ lưu trữ của mình. Để tạo website cho khách hàng, hãy nhấn vào tên khách hàng trong danh sách hoặc nút Thêm website.', addSite:'Thêm website', switchReseller:'Chuyển đổi sang Đại lý', moveTo:'Di chuyển đến', changeStatus:'Trạng thái thay đổi', remove:'Gỡ bỏ', unsupported:'Chưa hỗ trợ trong bản thử nghiệm', search:'Tìm kiếm', total:'Tổng cộng {n} mục', page:'Trang', first:'Đầu tiên', last:'Cuối cùng', perPage:'Các mục trên mỗi trang', all:'Tất cả', customerName:'Tên khách hàng', subscriptions:'Thuê bao', provider:'Nhà cung cấp', loginAs:'Đăng nhập là khách hàng', needLogin:'Hãy đăng nhập ở Trang chủ để xem danh sách khách hàng.', empty:'Không có khách hàng nào.', siteTitle:'Thêm website', siteDesc:'Nhập thông tin website mới cho khách hàng. Công việc sẽ được đưa vào hàng đợi.', required:'Trường bắt buộc', ok:'Đưa vào hàng đợi', cancel:'Hủy', back:'Quay lại', customer:'Khách hàng', siteInfo:'Thông tin website', addCustomer:'Thêm khách hàng', activate:'Kích hoạt', suspend:'Tạm ngưng', suspended:'Bị tạm ngưng', confirmRemove:'Nhấn lần nữa để xác nhận gỡ bỏ', contactInfo:'Thông tin liên hệ', created:'Ngày tạo', passHint:'Mật khẩu tối thiểu 12 ký tự', reqFailed:'Yêu cầu thất bại', drawerTitle:'Đang thêm Miền mới', chooseDomain:'Chọn tên miền của bạn', registered:'Tên miền đã đăng ký', registeredDesc:'Tôi có tên miền đã đăng ký', temp:'Tên miền tạm thời', tempDesc:'Tôi chưa có tên miền đã đăng ký', domainLabel:'Tên miền đã đăng ký', webSpace:'Không gian web', newSub:'Tạo thuê bao mới', setup:'Thiết lập không gian web', sysUser:'Thông tin đăng nhập người dùng hệ thống', sysUserDesc:'để truy cập những tập tin được lưu trữ qua FTP và RDP', notSaved:'Tên người dùng và mật khẩu chưa được lưu trong bản thử nghiệm.', generate:'Khởi tạo', showHide:'Hiện/ẩn mật khẩu', addDomain:'Thêm miền', tempUnsupported:'Tên miền tạm thời chưa được hỗ trợ.', sitesDesc:'Đây là nơi bạn thiết lập và quản lý các website của khách hàng.', state:'Trạng thái', contactName:'Tên liên hệ', status:'Trạng thái', active:'Hoạt động', role:'Vai trò', editContact:'Chỉnh sửa thông tin liên hệ', changeLogin:'Thay đổi thông tin đăng nhập' },
  en: { home:'Home', customers:'Customers', sites:'Websites', hostingSvc:'Hosting Services', customersDesc:'Manage your hosting customer accounts here. To create a website for a customer, click the customer name in the list or use Add website.', addSite:'Add website', switchReseller:'Switch to Reseller', moveTo:'Move to', changeStatus:'Change status', remove:'Remove', unsupported:'Not supported in this alpha', search:'Search', total:'Total {n} items', page:'Page', first:'First', last:'Last', perPage:'Items per page', all:'All', customerName:'Customer name', subscriptions:'Subscriptions', provider:'Provider', loginAs:'Log in as customer', needLogin:'Sign in on Home to see the customer list.', empty:'No customers.', siteTitle:'Add website', siteDesc:'Enter the new website details for the customer. The job will be queued.', required:'Required field', ok:'Queue job', cancel:'Cancel', back:'Back', customer:'Customer', siteInfo:'Website details', addCustomer:'Add customer', activate:'Activate', suspend:'Suspend', suspended:'Suspended', confirmRemove:'Click again to confirm removal', contactInfo:'Contact information', created:'Created', passHint:'Password must be at least 12 characters', reqFailed:'Request failed', drawerTitle:'Adding a new domain', chooseDomain:'Choose your domain name', registered:'Registered domain name', registeredDesc:'I have a registered domain name', temp:'Temporary domain name', tempDesc:'I do not have a registered domain name yet', domainLabel:'Registered domain name', webSpace:'Web space', newSub:'Create a new subscription', setup:'Web space setup', sysUser:'System user credentials', sysUserDesc:'to access files stored via FTP and RDP', notSaved:'Username and password are not saved in this alpha.', generate:'Generate', showHide:'Show/hide password', addDomain:'Add domain', tempUnsupported:'Temporary domain names are not supported yet.', sitesDesc:'Set up and manage this customer\'s websites here.', state:'State', contactName:'Contact name', status:'Status', active:'Active', role:'Role', editContact:'Edit contact info', changeLogin:'Change login info' }
};
createApp({
 setup() {
  const lang=ref('vi'), status=ref('…'), devKey=ref(''), metrics=ref(null), services=ref([]), metricsError=ref('');
  const username=ref(''), password=ref(''), token=ref(''), principal=ref(null), authError=ref(''), signingIn=ref(false);
  const tenant=ref(''), server=ref(''), platform=ref('windows'), name=ref(''), hostname=ref(''), port=ref(80), jobs=ref(null), result=ref(''), serverMetrics=ref(null);
  let idempotencyKey = null, jobsGeneration = 0, metricsGeneration = 0, authGeneration = 0, resultGeneration = 0;
  watch([tenant, server, platform, name, hostname, port], () => { idempotencyKey = null; resultGeneration++; }, { flush:'sync' });
  watch(tenant, () => { jobsGeneration++; jobs.value=null; result.value=''; }, { flush:'sync' });
  watch([tenant, server], () => { metricsGeneration++; serverMetrics.value=null; }, { flush:'sync' });
  const authHeaders = () => ({ Authorization:`Bearer ${token.value}` });
  const gib = n => (n/1073741824).toFixed(2)+' GiB';
  fetch('/api/v1/health').then(r => { if(!r.ok) throw Error(); return r.json(); }).then(x => status.value=x.status).catch(() => status.value='offline');
  async function loadMetrics() {
   metricsError.value=''; metrics.value=null; services.value=[];
   try {
    const headers={'X-ESC-Dev-Key':devKey.value};
    const [a,b]=await Promise.all([fetch('/api/v1/metrics/host',{headers}),fetch('/api/v1/metrics/services',{headers})]);
    if(!a.ok || !b.ok) throw Error('HTTP '+(!a.ok?a.status:b.status));
    metrics.value=await a.json(); services.value=await b.json();
   } catch(e) { metricsError.value=e.message; }
  }
  async function signIn() {
   if (signingIn.value) return;
   const generation=++authGeneration;
   signingIn.value=true; authError.value=''; token.value=''; principal.value=null;
   try {
    const response=await fetch('/api/v1/auth/login',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({username:username.value,password:password.value})});
    if(!response.ok) throw Error('HTTP '+response.status);
    const accessToken=(await response.json()).accessToken;
    const me=await fetch('/api/v1/auth/me',{headers:{Authorization:`Bearer ${accessToken}`}});
    if(!me.ok) throw Error('HTTP '+me.status);
    const user=await me.json();
    if(generation!==authGeneration) return;
    token.value=accessToken; principal.value=user; tenant.value=user.tenants[0] || '';
   } catch(e) { if(generation===authGeneration) { token.value=''; principal.value=null; authError.value=e.message; } }
   finally { if(generation===authGeneration) { password.value=''; signingIn.value=false; } }
  }
  function signOut() { authGeneration++; resultGeneration++; signingIn.value=false; jobsGeneration++; metricsGeneration++; token.value=''; principal.value=null; jobs.value=null; result.value=''; serverMetrics.value=null; idempotencyKey=null; }
  async function validate() {
   try {
    const r=await fetch('/api/v1/validate/site',{method:'POST',headers:{'Content-Type':'application/json','X-ESC-Dev-Key':devKey.value},body:JSON.stringify({name:name.value,hostname:hostname.value,port:Number(port.value)})});
    result.value=r.status===401?'HTTP 401':JSON.stringify(await r.json(),null,2);
   } catch { result.value=messages[lang.value].failure; }
  }
  async function loadJobs() {
   result.value=''; jobs.value=null;
   const generation=++jobsGeneration, requestedTenant=tenant.value, requestedToken=token.value;
   try {
    const r=await fetch('/api/v1/tenants/'+encodeURIComponent(requestedTenant)+'/jobs',{headers:authHeaders()});
    if(!r.ok)throw Error('HTTP '+r.status);
    const data=await r.json();
    if(generation===jobsGeneration && tenant.value===requestedTenant && token.value===requestedToken) jobs.value=data;
   } catch(e){ if(generation===jobsGeneration && token.value===requestedToken){jobs.value=null;result.value=e.message;} }
  }
  async function loadServerMetrics() {
   result.value=''; serverMetrics.value=null;
   const generation=++metricsGeneration, requestedTenant=tenant.value, requestedServer=server.value, requestedToken=token.value;
   try {
    const r=await fetch('/api/v1/tenants/'+encodeURIComponent(requestedTenant)+'/servers/'+encodeURIComponent(requestedServer)+'/metrics',{headers:authHeaders()});
    if(!r.ok)throw Error('HTTP '+r.status);
    const data=await r.json();
    if(generation===metricsGeneration && tenant.value===requestedTenant && server.value===requestedServer && token.value===requestedToken) serverMetrics.value=data;
   } catch(e){ if(generation===metricsGeneration && token.value===requestedToken) result.value=e.message; }
  }
  async function enqueue() {
   result.value='';
   const generation=++resultGeneration, requestedTenant=tenant.value, requestedToken=token.value;
   try {
    idempotencyKey ||= crypto.randomUUID();
    const r=await fetch('/api/v1/tenants/'+encodeURIComponent(tenant.value)+'/jobs',{method:'POST',headers:{...authHeaders(),'Content-Type':'application/json','Idempotency-Key':idempotencyKey},body:JSON.stringify({serverId:server.value,platform:platform.value,name:name.value,hostname:hostname.value,port:Number(port.value)})});
    if(!r.ok)throw Error('HTTP '+r.status);
    const data=await r.json();
    if(generation===resultGeneration && tenant.value===requestedTenant && token.value===requestedToken) result.value=JSON.stringify(data,null,2);
   } catch(e){if(generation===resultGeneration && tenant.value===requestedTenant && token.value===requestedToken) result.value=e.message;}
  }

  const page=ref('home'), q=ref(''), perPage=ref(10), pageNo=ref(1), selected=ref([]);
  const apiCustomers=ref(null), custMsg=ref(''), confirmRemove=ref(false), nc=ref({contactName:'',email:'',username:'',password:''}), ec=ref({contactName:'',email:''});
  const isAdmin=computed(()=>!!principal.value&&principal.value.role==='Admin');
  const info=computed(()=>Object.fromEntries((apiCustomers.value||[]).map(c=>[c.tenantId,c])));
  const customers=computed(()=>apiCustomers.value?apiCustomers.value.map(c=>c.tenantId):(principal.value?(principal.value.tenants||[]):[]));
  const cur=computed(()=>info.value[tenant.value]||null);
  const call=async(method,url,body)=>{const r=await fetch(url,{method,headers:{...authHeaders(),...(body?{'Content-Type':'application/json'}:{})},body:body?JSON.stringify(body):undefined});if(!r.ok)throw new Error(x[lang.value].reqFailed+' ('+r.status+')');return r.status===204?null:r.json();};
  const loadCustomers=async()=>{custMsg.value='';try{apiCustomers.value=await call('GET','/api/v1/customers');}catch(e){apiCustomers.value=null;custMsg.value=e.message;}};
  watch(principal,p=>{apiCustomers.value=null;selected.value=[];if(p&&p.role==='Admin')loadCustomers();});
  const addCustomer=async()=>{custMsg.value='';try{await call('POST','/api/v1/customers',nc.value);const u=nc.value.username;nc.value={contactName:'',email:'',username:'',password:''};await loadCustomers();openCustomer(u);}catch(e){custMsg.value=e.message;}};
  const genCustPass=()=>{const c='abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789!@#$%';const a=new Uint32Array(16);crypto.getRandomValues(a);nc.value.password=Array.from(a,n=>c[n%c.length]).join('');showPw.value=true;};
  const setStatus=async status=>{custMsg.value='';try{for(const t of selected.value)await call('PUT','/api/v1/customers/'+encodeURIComponent(t)+'/status',{status});selected.value=[];await loadCustomers();}catch(e){custMsg.value=e.message;}};
  const removeSelected=async()=>{if(!confirmRemove.value){confirmRemove.value=true;return;}confirmRemove.value=false;custMsg.value='';try{for(const t of selected.value)await call('DELETE','/api/v1/customers/'+encodeURIComponent(t));selected.value=[];await loadCustomers();}catch(e){custMsg.value=e.message;}};
  const editContact=()=>{ec.value={contactName:cur.value?cur.value.contactName:'',email:cur.value?cur.value.email:''};page.value='editcontact';};
  const saveContact=async()=>{custMsg.value='';try{await call('PUT','/api/v1/customers/'+encodeURIComponent(tenant.value),ec.value);await loadCustomers();page.value='customer';}catch(e){custMsg.value=e.message;}};
  const setOne=async status=>{try{await call('PUT','/api/v1/customers/'+encodeURIComponent(tenant.value)+'/status',{status});await loadCustomers();}catch(e){custMsg.value=e.message;}};
  const filtered=computed(()=>customers.value.filter(c=>c.toLowerCase().includes(q.value.trim().toLowerCase())));
  const pages=computed(()=>perPage.value===0?1:Math.max(1,Math.ceil(filtered.value.length/perPage.value)));
  const paged=computed(()=>perPage.value===0?filtered.value:filtered.value.slice((pageNo.value-1)*perPage.value,pageNo.value*perPage.value));
  watch([q,perPage],()=>{pageNo.value=1;});
  const toggleAll=e=>{selected.value=e.target.checked?[...paged.value]:[];};
  const tab=ref('sites'), domType=ref('registered'), open=ref(true), showPw=ref(false), sysUser=ref('sysuser_'+Math.random().toString(36).slice(2,5)), sysPass=ref(''), formError=ref('');
  const genPass=()=>{const c='abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789!@#$%';const a=new Uint32Array(14);crypto.getRandomValues(a);sysPass.value=Array.from(a,n=>c[n%c.length]).join('');showPw.value=true;};
  const closeDrawer=()=>{page.value=tenant.value?'customer':'customers';};
  const submitSite=()=>{formError.value='';if(domType.value==='temp'){formError.value=x[lang.value].tempUnsupported;return;}enqueue();};
  const openCustomer=id=>{tenant.value=id;tab.value='sites';page.value='customer';if(token.value)loadJobs();};
  return {apiCustomers,custMsg,confirmRemove,nc,ec,isAdmin,info,cur,addCustomer,genCustPass,setStatus,removeSelected,editContact,saveContact,setOne,domType,open,showPw,sysUser,sysPass,formError,genPass,closeDrawer,submitSite,tab,page,q,perPage,pageNo,customers,filtered,paged,pages,openCustomer,x,selected,toggleAll,lang,status,devKey,metrics,services,metricsError,username,password,token,principal,authError,signingIn,tenant,server,platform,name,hostname,port,jobs,result,messages,gib,loadMetrics,signIn,signOut,validate,loadJobs,enqueue,loadServerMetrics,serverMetrics};
 },
 template:`<div class="shell"><aside class="sidebar"><div class="logo">esc<span>hosting</span></div><nav>
 <button type="button" class="nav" :class="{on:page==='home'}" @click="page='home'">⌂ {{x[lang].home}}</button>
 <div class="nav-group">{{x[lang].hostingSvc}}</div>
 <button type="button" class="nav" :class="{on:page==='customers'||page==='site'}" @click="page='customers'">☺ {{x[lang].customers}}<b>{{customers.length}}</b></button>
 </nav></aside>
 <div class="content"><div class="topbar"><span class="who">{{principal ? principal.id : ''}}</span><button class="language" type="button" @click="lang=lang==='vi'?'en':'vi'">{{lang==='vi'?'English':'Tiếng Việt'}}</button></div>
 <main>
 <div v-if="page==='home'"><nav class="crumb">{{x[lang].home}}</nav><h1>ESC Hosting Panel</h1><p class="lead">{{messages[lang].subtitle}}</p>
  <section><h2>{{messages[lang].health}}</h2><p class="status" :class="status==='ok' ? 'status-ok' : (status==='offline' ? 'status-offline' : 'status-pending')" role="status"><span class="status-dot" aria-hidden="true"></span>{{status}}</p><label>{{messages[lang].key}}<input type="password" v-model="devKey" autocomplete="off"></label></section>
 <section><h2>{{messages[lang].metrics}}</h2><button type="button" @click="loadMetrics">{{messages[lang].load}}</button><p v-if="metricsError" role="alert">{{metricsError}}</p><div v-if="metrics"><p>{{metrics.machineName}} · {{metrics.collectedAtUtc}}</p><p v-if="metrics.cpuPercent !== null">CPU: {{metrics.cpuPercent}}%</p><p v-if="metrics.memory">{{messages[lang].memory}}: {{gib(metrics.memory.availableBytes)}} / {{gib(metrics.memory.totalBytes)}}</p><p v-for="service in services" :key="service.name">{{service.name}}: {{service.state}}</p><p v-for="disk in metrics.disks" :key="disk.name">{{disk.name}} — {{messages[lang].disk}}: {{gib(disk.availableBytes)}} / {{gib(disk.totalBytes)}}</p></div></section>
 <section><h2>{{messages[lang].login}}</h2><form v-if="!principal" @submit.prevent="signIn"><label>{{messages[lang].username}}<input v-model="username" autocomplete="username" required></label><label>{{messages[lang].password}}<input type="password" v-model="password" autocomplete="current-password" required></label><button :disabled="signingIn">{{messages[lang].signin}}</button></form><div v-else><p>{{messages[lang].session}}: {{principal.id}} · {{principal.role}}</p><button type="button" @click="signOut">{{messages[lang].signout}}</button></div><p v-if="authError" role="alert">{{authError}}</p></section>
 </div>
 <div v-else-if="page==='customers'||(page==='site'&&!tenant)"><nav class="crumb"><a href="#" @click.prevent="page='home'">{{x[lang].home}}</a> &gt;</nav><h1>{{x[lang].customers}}</h1><p class="lead">{{x[lang].customersDesc}}</p>
 <div class="toolbar"><button type="button" class="pbtn primary" :disabled="!isAdmin" @click="page='newcustomer'">＋ {{x[lang].addCustomer}}</button><button type="button" class="pbtn" :disabled="!principal" @click="page='site'">＋ {{x[lang].addSite}}</button><button type="button" class="pbtn" disabled :title="x[lang].unsupported">{{x[lang].switchReseller}}</button><button type="button" class="pbtn" disabled :title="x[lang].unsupported">{{x[lang].moveTo}}</button><button type="button" class="pbtn" :disabled="!isAdmin||!selected.length" @click="setStatus('Active')">▶ {{x[lang].activate}}</button><button type="button" class="pbtn" :disabled="!isAdmin||!selected.length" @click="setStatus('Suspended')">⏸ {{x[lang].suspend}}</button><button type="button" class="pbtn" :disabled="!isAdmin||!selected.length" @click="removeSelected">✕ {{confirmRemove?x[lang].confirmRemove:x[lang].remove}}</button></div><p v-if="custMsg" role="alert">{{custMsg}}</p>
 <div class="searchbox"><input v-model="q" :aria-label="x[lang].search" :placeholder="x[lang].search"></div>
 <p v-if="!principal" class="notice">{{x[lang].needLogin}}</p>
 <template v-else>
 <div class="listbar"><span>{{x[lang].total.replace('{n}',filtered.length)}}</span><span v-if="pages>1">{{x[lang].page}}: <a v-for="n in pages" :key="n" href="#" :class="{cur:n===pageNo}" @click.prevent="pageNo=n">{{n}}</a></span><span>{{x[lang].perPage}}: <a v-for="n in [10,25,100,0]" :key="n" href="#" :class="{cur:n===perPage}" @click.prevent="perPage=n">{{n===0?x[lang].all:n}}</a></span></div>
 <table class="ptable"><thead><tr><th class="chk"><input type="checkbox" @change="toggleAll" :aria-label="x[lang].customerName"></th><th>{{x[lang].customerName}} ↑</th><th>{{x[lang].subscriptions}}</th><th>{{x[lang].provider}}</th><th></th></tr></thead>
 <tbody><tr v-for="c in paged" :key="c"><td class="chk"><input type="checkbox" v-model="selected" :value="c"></td><td><span class="ok-dot" :class="{off:info[c]&&info[c].status==='Suspended'}" aria-hidden="true">{{info[c]&&info[c].status==='Suspended'?'‖':'✔'}}</span> <a href="#" @click.prevent="openCustomer(c)">{{info[c]&&info[c].contactName?info[c].contactName+' ('+c+')':c}}</a></td><td>—</td><td>{{principal.id}}</td><td><a href="#" @click.prevent="openCustomer(c)">➜ {{x[lang].loginAs}}</a></td></tr>
 <tr v-if="paged.length===0"><td colspan="5">{{x[lang].empty}}</td></tr></tbody></table></template>
 </div>
 <div v-else-if="page==='customer'||page==='site'"><nav class="crumb"><a href="#" @click.prevent="page='home'">{{x[lang].home}}</a> &gt; <a href="#" @click.prevent="page='customers'">{{x[lang].customers}}</a> &gt;</nav><h1>{{tenant}}</h1>
 <div class="detail"><div class="main-col">
 <div class="tabs"><button type="button" :class="{on:tab==='sites'}" @click="tab='sites'">{{x[lang].sites}}</button><button type="button" :class="{on:tab==='subs'}" @click="tab='subs'">{{x[lang].subscriptions}}</button></div>
 <template v-if="tab==='sites'"><p class="lead">{{x[lang].sitesDesc}}</p>
 <div class="toolbar"><button type="button" class="pbtn primary" @click="page='site'">＋ {{x[lang].addSite}}</button><button type="button" class="pbtn" :disabled="!token" @click="loadJobs">↻ {{messages[lang].refresh}}</button><button type="button" class="pbtn" disabled :title="x[lang].unsupported">✕ {{x[lang].remove}}</button></div>
 <p v-if="jobs===null" class="notice">{{x[lang].needLogin}}</p>
 <template v-else><div class="listbar"><span>{{x[lang].total.replace('{n}',jobs.length)}}</span></div>
 <table class="ptable"><thead><tr><th class="chk"><input type="checkbox" :aria-label="x[lang].sites"></th><th>{{messages[lang].host}}</th><th>{{messages[lang].name}}</th><th>{{messages[lang].server}}</th><th>{{x[lang].state}}</th></tr></thead>
 <tbody><tr v-for="job in jobs" :key="job.jobId"><td class="chk"><input type="checkbox"></td><td>{{job.hostname}}</td><td>{{job.siteName}}</td><td>{{job.serverId}}</td><td>{{job.leaseExpired ? messages[lang].expired : job.state}}</td></tr><tr v-if="jobs.length===0"><td colspan="5">{{messages[lang].noJobs}}</td></tr></tbody></table></template></template>
 <p v-else class="lead">—</p></div>
 <aside class="infobox"><p>{{x[lang].contactName}}: <b>{{cur?cur.contactName:tenant}}</b></p><p v-if="cur">Email: <a :href="'mailto:'+cur.email">{{cur.email}}</a></p><p v-if="isAdmin&&cur"><a href="#" @click.prevent="editContact">✎ {{x[lang].editContact}}</a></p><p v-if="cur">{{x[lang].created}}: <b>{{cur.createdUtc.slice(0,10)}}</b></p><p>{{x[lang].status}}: <span class="ok-dot" :class="{off:cur&&cur.status==='Suspended'}">{{cur&&cur.status==='Suspended'?'‖':'✔'}}</span> <b>{{cur&&cur.status==='Suspended'?x[lang].suspended:x[lang].active}}</b> <template v-if="isAdmin&&cur">[<a href="#" @click.prevent="setOne(cur.status==='Active'?'Suspended':'Active')">{{cur.status==='Active'?x[lang].suspend:x[lang].activate}}</a>]</template></p><p>{{x[lang].provider}}: <b>{{principal ? principal.id : '—'}}</b></p><p v-if="cur">{{messages[lang].username}}: <b>{{cur.username}}</b></p><p><a href="#" @click.prevent="x[lang].unsupported&&0" class="dis" :title="x[lang].unsupported">🔑 {{x[lang].changeLogin}}</a></p><p><a href="#" @click.prevent class="dis" :title="x[lang].unsupported">➜ {{x[lang].loginAs}}</a></p></aside></div>
 </div>
 <div v-else-if="page==='newcustomer'"><nav class="crumb"><a href="#" @click.prevent="page='home'">{{x[lang].home}}</a> &gt; <a href="#" @click.prevent="page='customers'">{{x[lang].customers}}</a> &gt;</nav><h1>{{x[lang].addCustomer}}</h1>
 <form class="pform" @submit.prevent="addCustomer"><h2>{{x[lang].contactInfo}}</h2>
 <div class="row"><label for="c-name">{{x[lang].contactName}} *</label><div><input id="c-name" v-model="nc.contactName" maxlength="128" required></div></div>
 <div class="row"><label for="c-mail">Email *</label><div><input id="c-mail" type="email" v-model="nc.email" required></div></div>
 <h2>{{x[lang].sysUser}}</h2>
 <div class="row"><label for="c-user">{{messages[lang].username}} *</label><div><input id="c-user" v-model="nc.username" pattern="[a-z0-9._\\-]{3,64}" required autocomplete="off"></div></div>
 <div class="row"><label for="c-pass">{{messages[lang].password}} *</label><div class="passrow"><div class="pw"><input id="c-pass" :type="showPw?'text':'password'" v-model="nc.password" minlength="12" maxlength="128" required autocomplete="new-password"><button type="button" class="eye" :aria-label="x[lang].showHide" @click="showPw=!showPw">👁</button></div><button type="button" class="pbtn" @click="genCustPass">{{x[lang].generate}}</button></div></div>
 <p class="req">* {{x[lang].required}} · {{x[lang].passHint}}</p><p v-if="custMsg" role="alert">{{custMsg}}</p>
 <div class="actions"><button type="submit" class="pbtn primary">{{x[lang].addCustomer}}</button><button type="button" class="pbtn" @click="page='customers'">{{x[lang].cancel}}</button></div></form></div>
 <div v-else-if="page==='editcontact'"><nav class="crumb"><a href="#" @click.prevent="page='customers'">{{x[lang].customers}}</a> &gt; <a href="#" @click.prevent="page='customer'">{{tenant}}</a> &gt;</nav><h1>{{x[lang].editContact}}</h1>
 <form class="pform" @submit.prevent="saveContact"><div class="row"><label for="e-name">{{x[lang].contactName}} *</label><div><input id="e-name" v-model="ec.contactName" maxlength="128" required></div></div><div class="row"><label for="e-mail">Email *</label><div><input id="e-mail" type="email" v-model="ec.email" required></div></div><p v-if="custMsg" role="alert">{{custMsg}}</p>
 <div class="actions"><button type="submit" class="pbtn primary">OK</button><button type="button" class="pbtn" @click="page='customer'">{{x[lang].cancel}}</button></div></form></div>
 <div v-else></div>
 <div v-if="page==='site'" class="overlay" @click.self="closeDrawer"><aside class="drawer" role="dialog" aria-modal="true" :aria-label="x[lang].drawerTitle">
 <div class="dhead"><h2>{{x[lang].drawerTitle}}</h2><button type="button" class="dclose" :aria-label="x[lang].cancel" @click="closeDrawer">×</button></div>
 <form class="dbody" @submit.prevent="submitSite"><h3>{{x[lang].chooseDomain}}</h3>
 <div class="cards"><button type="button" class="dcard" :class="{on:domType==='registered'}" @click="domType='registered'"><b>◎ {{x[lang].registered}}</b><span>{{x[lang].registeredDesc}}</span></button><button type="button" class="dcard" :class="{on:domType==='temp'}" @click="domType='temp'"><b>➶ {{x[lang].temp}}</b><span>{{x[lang].tempDesc}}</span></button></div>
 <p class="notice">{{messages[lang].warning}}</p>
 <label class="fl" for="f-tenant">{{x[lang].customer}} <i>*</i></label><input id="f-tenant" v-model="tenant" required>
 <label class="fl" for="f-host">{{x[lang].domainLabel}} <i>*</i></label><div class="www"><span>www.</span><input id="f-host" v-model="hostname" placeholder="domain.name" required></div>
 <label class="fl" for="f-name">{{messages[lang].name}} <i>*</i></label><input id="f-name" v-model="name" required>
 <label class="fl" for="f-space">{{x[lang].webSpace}} <i>*</i></label><select id="f-space" class="narrow"><option>{{x[lang].newSub}}</option></select>
 <h3 class="sect" @click="open=!open"><span class="car">{{open?'⌃':'⌄'}}</span> {{x[lang].setup}}</h3>
 <div v-show="open" class="sub">
 <label class="fl" for="f-server">{{messages[lang].server}} <i>*</i></label><input id="f-server" v-model="server" required>
 <label class="fl" for="f-platform">{{messages[lang].platform}}</label><select id="f-platform" class="narrow" v-model="platform"><option value="windows">Windows</option><option value="linux">Linux</option></select>
 <label class="fl" for="f-port">{{messages[lang].port}} <i>*</i></label><input id="f-port" class="narrow" type="number" min="1" max="65535" v-model.number="port">
 <h4>{{x[lang].sysUser}}</h4><p class="hint">{{x[lang].sysUserDesc}}</p><p class="notice">{{x[lang].notSaved}}</p>
 <label class="fl" for="f-user">{{messages[lang].username}} <i>*</i></label><input id="f-user" class="narrow" v-model="sysUser">
 <label class="fl" for="f-pass">{{messages[lang].password}} <i>*</i></label><div class="passrow"><div class="pw"><input id="f-pass" :type="showPw?'text':'password'" v-model="sysPass"><button type="button" class="eye" :aria-label="x[lang].showHide" @click="showPw=!showPw">👁</button></div><button type="button" class="pbtn" @click="genPass">{{x[lang].generate}}</button></div>
 </div>
 <p v-if="formError" role="alert">{{formError}}</p>
 <div class="dfoot"><button type="button" class="pbtn" @click="closeDrawer">{{x[lang].back}}</button><button type="submit" class="pbtn primary" :disabled="!token">{{x[lang].addDomain}}</button><button type="button" class="pbtn" @click="validate">{{messages[lang].check}}</button></div>
 <div class="dres"><div v-if="serverMetrics"><h3>{{messages[lang].agentMetrics}}</h3><p>{{messages[lang].received}}: {{serverMetrics.receivedUtc}}</p><p>{{serverMetrics.snapshot.host.machineName}}</p><p v-if="serverMetrics.snapshot.host.cpuPercent !== null">CPU: {{serverMetrics.snapshot.host.cpuPercent}}%</p><p v-if="serverMetrics.snapshot.host.memory">{{messages[lang].memory}}: {{gib(serverMetrics.snapshot.host.memory.availableBytes)}} / {{gib(serverMetrics.snapshot.host.memory.totalBytes)}}</p><p v-for="service in serverMetrics.snapshot.services" :key="service.name">{{service.name}}: {{service.state}}</p><p v-for="disk in serverMetrics.snapshot.host.disks" :key="disk.name">{{disk.name}} — {{messages[lang].disk}}: {{gib(disk.availableBytes)}} / {{gib(disk.totalBytes)}}</p></div><pre v-if="result" aria-live="polite">{{result}}</pre><p v-if="jobs && jobs.length===0">{{messages[lang].noJobs}}</p><ul v-if="jobs"><li v-for="job in jobs" :key="job.jobId">{{job.siteName}} · {{job.hostname}} · {{job.serverId}} · {{job.leaseExpired ? messages[lang].expired : job.state}}</li></ul>
 </div></form></aside></div>
 </main></div></div>`
}).mount('#app');
