import { computed, onMounted, onUnmounted, ref, watch } from 'vue';
import { explain, stateLabel } from './feedback.js';
import UsagePanel from './UsagePanel.js';

const statuses = {
 active:['Hoạt động','Active'], suspended:['Tạm ngưng','Suspended'],
 expired:['Đã hết hạn','Expired'], cancelled:['Đã hủy','Cancelled']
};
const effectiveStatus = row => row.status === 'active' && row.endsUtc &&
 Date.parse(row.endsUtc) <= Date.now() ? 'expired' : row.status;

export default {
 components:{UsagePanel},
 props:{token:String,lang:String,principal:Object,tenant:String},
 emits:['tenant','manage','open-site'],
 setup(props,{emit}) {
  const admin = computed(() => props.principal?.role === 'Admin');
  const rows = ref([]), tenantRows = ref([]), total = ref(0), page = ref(1), size = ref(25);
  const search = ref(''), appliedSearch = ref(''), filter = ref('');
  const listBusy = ref(false), saving = ref(false), optionsBusy = ref(false);
  const error = ref(''), formError = ref(''), notice = ref(''), statusError = ref('');
  const formOpen = ref(false), dialog = ref(null), usage = ref(null);
  const tenants = ref([]), plans = ref([]);
  const target = ref(''), planId = ref(''), name = ref(''), expiration = ref('');
  const externalSource = ref(''), externalId = ref('');
  const method = ref(''), customize = ref(false), domainName = ref('');
  const selected = ref([]), detail = ref(null), tab = ref('websites');
  const sites = ref([]), sitesBusy = ref(false), sitesError = ref('');
  const scope = new AbortController();
  let listRequest;
  onUnmounted(() => { scope.abort(); listRequest?.abort(); });
  const t = (vi,en) => props.lang === 'vi' ? vi : en;
  const pagination = computed(() => Math.max(1,Math.ceil(total.value/size.value)));
  const state = row => statuses[effectiveStatus(row)]?.[props.lang==='vi'?0:1] ?? row.status;
  function date(value) {
   if (!value || !Number.isFinite(Date.parse(value))) return '—';
   return new Intl.DateTimeFormat(props.lang==='vi'?'vi-VN':'en-US',{dateStyle:'medium'}).format(new Date(value));
  }

  async function request(url, {method='GET', body, signal=scope.signal}={}) {
   const response = await fetch(url,{
    method, signal, cache:'no-store',
    headers:{ Authorization:'Bearer '+props.token, 'Content-Type':'application/json' },
    body:body===undefined?undefined:JSON.stringify(body)
   });
   if (!response.ok) {
    const details = await response.json().catch(() => null);
    throw Error(details?.code || 'HTTP '+response.status);
   }
   return response.status===204 ? null : response.json();
  }
  function sliceTenant() {
   const query = appliedSearch.value.toLocaleLowerCase();
   const matched = tenantRows.value.filter(row => (!filter.value||effectiveStatus(row)===filter.value) &&
    (!query||[row.displayName,row.planName,row.planCode].some(value=>String(value||'').toLocaleLowerCase().includes(query))));
   total.value = matched.length;
   page.value = Math.min(page.value,pagination.value);
   rows.value = matched.slice((page.value-1)*size.value,page.value*size.value);
  }

  async function load() {
   listRequest?.abort();
   const current = new AbortController();
   listRequest = current;
   error.value = '';
   listBusy.value = true;
   try {
    if (admin.value) {
     const params = new URLSearchParams({q:appliedSearch.value,status:filter.value,
      offset:String((page.value-1)*size.value),size:String(size.value)});
     const data = await request('/api/v1/admin/subscriptions?'+params,{signal:current.signal});
     if (current.signal.aborted) return;
     total.value = data.total;
     if (page.value > pagination.value) { page.value = pagination.value; return load(); }
     rows.value = data.items;
    } else {
     const result = props.tenant ? await request('/api/v1/tenants/'+encodeURIComponent(props.tenant)+'/subscriptions',{signal:current.signal}) : [];
     if (current.signal.aborted) return;
     tenantRows.value = result;
     sliceTenant();
    }
   } catch (e) {
    if (!current.signal.aborted) { error.value = explain(e,props.lang); rows.value=[]; total.value=0; }
   } finally {
    if (!current.signal.aborted) listBusy.value=false;
   }
  }
  function browse(reset=false) {
   if (reset) { appliedSearch.value=search.value.trim(); page.value=1; }
   usage.value=null; selected.value=[];
   if (admin.value) load();
   else sliceTenant();
  }
  function move(step) { page.value+=step; browse(); }
  onMounted(() => {
   if (!admin.value && !props.tenant && props.principal?.tenants?.length===1) emit('tenant',props.principal.tenants[0]);
   else load();
  });
  watch(() => props.tenant, () => {
   if (!admin.value) { page.value=1; rows.value=[]; tenantRows.value=[]; usage.value=null; load(); }
  });


  const siteTools = [
   ['files','Các tập tin','Files'],['databases','Cơ sở dữ liệu','Databases'],['transfer','FTP / SFTP','FTP / SFTP'],
   ['backup','Sao lưu','Backup'],['scheduled','Tác vụ định kỳ','Scheduled tasks'],
   ['redirects','Chuyển hướng','Redirects'],['github','GitHub','GitHub']
  ];
  const pendingTabs = [['mail','Thư','Mail'],['users','Người dùng','Users'],['accounts','Tài khoản','Accounts'],
   ['wordpress','WordPress','WordPress'],['seo','SEO','SEO']];
  const allSelected = computed(() => rows.value.length>0 && rows.value.every(r => selected.value.includes(r.subscriptionId)));
  const selectedRows = computed(() => rows.value.filter(r => selected.value.includes(r.subscriptionId)));
  const canSetStatus = computed(() => admin.value && selectedRows.value.length===1 &&
   ['active','suspended'].includes(effectiveStatus(selectedRows.value[0])));
  function toggleAll(event) {
   selected.value = event.target.checked ? rows.value.map(r => r.subscriptionId) : [];
  }
  async function openDetail(row, nextTab='websites') {
   usage.value=null; detail.value=row; tab.value=nextTab; sites.value=[]; sitesError.value='';
   const tenantId=row.tenantId||props.tenant;
   if (!tenantId) return;
   sitesBusy.value=true;
   try {
    const all = await request('/api/v1/tenants/'+encodeURIComponent(tenantId)+'/websites');
    if (detail.value?.subscriptionId!==row.subscriptionId) return;
    sites.value = all.filter(site => site.subscriptionId===row.subscriptionId && !site.deprovisionedUtc);
   } catch(e) {
    if (!scope.signal.aborted) sitesError.value=explain(e,props.lang);
   } finally { sitesBusy.value=false; }
  }
  function closeDetail() { detail.value=null; sites.value=[]; sitesError.value=''; }
  const detailStatus = computed(() => detail.value ? state(detail.value) : '');

  async function openForm() {
   if (!admin.value||saving.value||optionsBusy.value) return;
   formOpen.value=true; optionsBusy.value=true; formError.value=''; notice.value='';
   method.value='';customize.value=false;domainName.value='';
   target.value='';planId.value='';name.value='';expiration.value='';
   externalSource.value='';externalId.value='';
   try {
    tenants.value=await request('/api/v1/admin/tenants');
    plans.value=(await request('/api/v1/admin/service-plans')).filter(item=>item.enabled);
    target.value=tenants.value.find(item=>item.tenantId===props.tenant)?.tenantId ??
     (tenants.value.length===1?tenants.value[0].tenantId:'');
    planId.value=plans.value.length===1?plans.value[0].planId:'';
   } catch(e) {
    if (!scope.signal.aborted) formError.value=explain(e,props.lang);
   } finally { optionsBusy.value=false; }
  }

  async function create() {
   if (!name.value.trim()&&domainName.value.trim()) name.value=domainName.value.trim().toLowerCase();
   if (saving.value||optionsBusy.value||!target.value||!planId.value||!name.value.trim()) return;
   const endsUtc = expiration.value ? new Date(expiration.value+'T23:59:59') : null;
   if (endsUtc && (!Number.isFinite(endsUtc.getTime())||endsUtc<=new Date())) {
    formError.value=t('Chọn ngày hết hạn trong tương lai.','Choose a future expiration date.');
    return;
   }
   saving.value=true; formError.value='';
   try {
    await request('/api/v1/admin/tenants/'+encodeURIComponent(target.value)+'/subscriptions',{
     method:'POST',body:{planId:planId.value,displayName:name.value.trim(),
      endsUtc:endsUtc?.toISOString()??null,externalSource:externalSource.value.trim()||null,
      externalServiceId:externalId.value.trim()||null}
    });
    const created=name.value.trim();
    notice.value=t('Đã tạo thuê bao ','Created subscription ')+created;
    formOpen.value=false; search.value=''; filter.value='';
    await loadFirst();
    const row=rows.value.find(r=>r.displayName===created&&r.tenantId===target.value);
    if (customize.value&&row) await openDetail(row);
   } catch(e) {
    if (!scope.signal.aborted) formError.value=explain(e,props.lang);
   } finally { saving.value=false; }
  }
  async function loadFirst() { appliedSearch.value=search.value.trim(); page.value=1; await load(); }
  function chooseStatus(row) {
   if (!admin.value || saving.value || !['active','suspended'].includes(effectiveStatus(row))) return;
   dialog.value=row; statusError.value='';
  }
  async function changeStatus() {
   if (!dialog.value||saving.value) return;
   const row=dialog.value;
   const next=row.status==='active'?'suspended':'active';
   saving.value=true;statusError.value='';notice.value='';
   try {
    await request('/api/v1/admin/subscriptions/'+encodeURIComponent(row.subscriptionId)+'/status',{
     method:'PUT',body:{status:next}
    });
    dialog.value=null;
    notice.value=t('Đã cập nhật trạng thái thuê bao. Theo dõi tác vụ IIS ở mục Website.','Subscription status updated. Track IIS jobs under Websites.');
    await load();
   } catch(e) {
    if (!scope.signal.aborted) statusError.value=e.message==='HTTP 409'
     ? t('Thuê bao chưa thể đổi trạng thái. Kiểm tra tác vụ đang chạy, ngày hết hạn và hạn mức.',
        'The status cannot change yet. Check running jobs, expiry and quotas.')
     : explain(e,props.lang);
   } finally { saving.value=false; }
  }

  return {admin,rows,total,page,size,search,filter,pagination,listBusy,saving,optionsBusy,
   error,formError,notice,statusError,formOpen,dialog,usage,tenants,plans,target,planId,name,expiration,
   externalSource,externalId,method,customize,domainName,selected,detail,tab,sites,sitesBusy,sitesError,siteTools,pendingTabs,allSelected,selectedRows,canSetStatus,toggleAll,openDetail,closeDetail,detailStatus,stateLabel,t,state,date,effectiveStatus,statuses,load,browse,move,openForm,create,chooseStatus,changeStatus};
 },
template:`<section class="customer-page subscriptions-page">
  <template v-if="!detail">
  <nav class="plesk-crumb">{{t('Thuê bao','Subscriptions')}}</nav>
  <div class="customer-heading">
   <div><h2>{{t('Thuê bao','Subscriptions')}}</h2><p>{{t('Thuê bao là gói hosting gắn với một khách hàng. Mở thuê bao để quản lý website, tập tin, cơ sở dữ liệu và thống kê.','A subscription is a hosting plan owned by a customer. Open one to manage websites, files, databases and statistics.')}}</p></div>
  </div>
  <div class="plesk-toolbar actions">
   <button v-if="admin" type="button" :disabled="saving||optionsBusy||formOpen||listBusy" @click="openForm">+ {{t('Thêm thuê bao','Add subscription')}}</button>
   <button type="button" class="language" disabled :title="t('Chưa có API đổi gói','Plan change API not available')">{{t('Thay đổi gói dịch vụ','Change plan')}}</button>
   <button type="button" class="language" disabled :title="t('Chưa có API đổi người đăng ký','Subscriber change API not available')">{{t('Thay đổi người đăng ký','Change subscriber')}}</button>
   <button v-if="admin" type="button" class="language" :disabled="saving||!canSetStatus" :title="t('Chọn đúng một thuê bao','Select exactly one subscription')" @click="chooseStatus(selectedRows[0])">{{t('Đặt trạng thái','Set status')}}</button>
   <button type="button" class="language" disabled :title="t('Chưa có API gỡ bỏ','Remove API not available')">{{t('Gỡ bỏ','Remove')}}</button>
   <button type="button" class="language" :disabled="listBusy||saving" @click="load">{{t('Làm mới','Refresh')}}</button>
  </div>
  <div v-if="formOpen" class="plesk-drawer-backdrop" @click.self="!saving&&(formOpen=false)">
  <form class="plesk-drawer onboarding-step" @submit.prevent="create">
   <h3>{{t('Thêm thuê bao của bạn','Add your subscription')}}</h3>
   <template v-if="!method">
    <p>{{t('Chọn cách tạo trang web','Choose how to create the site')}}</p>
    <div class="method-grid">
     <button type="button" class="method-card" @click="method='blank'"><strong>{{t('Trang web trống','Blank site')}}</strong><small>{{t('Tạo thuê bao, thêm website sau','Create the subscription, add websites later')}}</small></button>
     <button v-for="m in [['Tải lên tập tin','Upload files'],['Sitejet','Sitejet'],['Trình tạo AI','AI generator'],['Git','Git'],['WordPress','WordPress'],['Nhập ứng dụng','Import app'],['Node.js','Node.js'],['Laravel','Laravel'],['Mail hosting','Mail hosting']]" :key="m[1]" type="button" class="method-card" disabled :title="t('Chưa hỗ trợ','Not supported yet')"><strong>{{t(m[0],m[1])}}</strong><small>{{t('Chưa hỗ trợ','Not supported yet')}}</small></button>
    </div>
    <div class="actions"><button type="button" class="language" @click="formOpen=false">{{t('Hủy','Cancel')}}</button></div>
   </template>
   <template v-else>
   <fieldset :disabled="saving||optionsBusy"><legend>{{t('Trang web trống','Blank site')}}</legend>
    <div class="fields">
     <label>{{t('Tên miền (tùy chọn, dùng làm tên thuê bao)','Domain (optional, used as subscription name)')}}<input v-model.trim="domainName" maxlength="128" placeholder="example.com"></label>
     <label>{{t('Khách hàng','Customer')}}<select v-model="target" required><option value="">—</option><option v-for="item in tenants" :key="item.tenantId" :value="item.tenantId">{{item.displayName}} · {{item.tenantId}}</option></select></label>
     <label>{{t('Gói dịch vụ','Service plan')}}<select v-model="planId" required><option value="">—</option><option v-for="item in plans" :key="item.planId" :value="item.planId">{{item.displayName}} · {{item.planCode}}</option></select></label>
     <label>{{t('Tên thuê bao','Subscription name')}}<input v-model.trim="name" maxlength="128" :required="!domainName"></label>
     <label>{{t('Ngày hết hạn (tùy chọn)','Expiration date (optional)')}}<input type="date" v-model="expiration"></label>
    </div>
    <label class="check"><input type="checkbox" v-model="customize"> {{t('Tùy chỉnh thuê bao sau khi tạo','Customize the subscription after creation')}}</label>
    <details><summary>{{t('Cài đặt thuê bao bổ sung','Additional subscription settings')}}</summary>
     <div class="fields">
      <label>{{t('Địa chỉ IP','IP address')}}<input disabled :placeholder="t('Chưa hỗ trợ','Not supported yet')"></label>
      <label>{{t('Tên người dùng hệ thống','System user name')}}<input disabled :placeholder="t('Chưa hỗ trợ','Not supported yet')"></label>
      <label>{{t('Mô tả','Description')}}<textarea disabled rows="2" :placeholder="t('Chưa hỗ trợ','Not supported yet')"></textarea></label>
      <label>{{t('Nguồn đối soát','External source')}}<input v-model.trim="externalSource" maxlength="32" pattern="[A-Za-z0-9._\\-]+"></label>
      <label>{{t('Mã dịch vụ','Service ID')}}<input v-model.trim="externalId" maxlength="128" pattern="[A-Za-z0-9._\\-]+"></label>
     </div>
    </details>
   </fieldset>
   <p v-if="formError" role="alert">{{formError}}</p>
   <p v-if="optionsBusy" role="status">{{t('Đang tải khách hàng và gói…','Loading customers and plans…')}}</p>
   <p v-else-if="!tenants.length||!plans.length">{{t('Cần có khách hàng và gói dịch vụ đang bật.','A customer and an enabled plan are required.')}}</p>
   <div class="actions"><button type="button" class="language" :disabled="saving" @click="method=''">{{t('Quay lại','Back')}}</button>
    <button :disabled="saving||optionsBusy||!target||!planId||(!name&&!domainName)">{{t('Thêm thuê bao','Add subscription')}}</button></div>
   </template>
  </form></div>
  <label v-if="!admin&&principal.tenants.length>1">{{t('Khách hàng','Customer')}}<select :value="tenant" @change="$emit('tenant',$event.target.value)">
   <option value="">—</option><option v-for="id in principal.tenants" :key="id" :value="id">{{id}}</option>
  </select></label>
  <form class="subscription-filters" @submit.prevent="browse(true)">
   <label>{{t('Tìm tên thuê bao, khách hàng hoặc gói','Search subscriptions, customers or plans')}}<input v-model="search" type="search" maxlength="200"></label>
   <label>{{t('Trạng thái','Status')}}<select v-model="filter" :disabled="listBusy" @change="browse(true)">
    <option value="">{{t('Tất cả','All')}}</option><option v-for="(labels,key) in statuses" :key="key" :value="key">{{t(...labels)}}</option>
   </select></label>
   <button type="submit" class="language" :disabled="listBusy">{{t('Tìm','Search')}}</button>
  </form>
  <p v-if="notice" class="notice" role="status">{{notice}}</p>
  <p v-if="error" role="alert">{{error}}</p>
  <p class="plesk-total">{{t('Tổng số','Total')}}: {{total}}</p>
  <div class="table-wrap customer-table"><table>
   <thead><tr><th><input type="checkbox" :checked="allSelected" :aria-label="t('Chọn tất cả','Select all')" @change="toggleAll"></th>
    <th>{{t('Thuê bao (gói dịch vụ)','Subscription (plan)')}}</th><th>{{t('Người đăng ký','Subscriber')}}</th>
    <th>{{t('Ngày cài đặt','Setup date')}}</th><th>{{t('Ngày hết hạn','Expiry date')}}</th><th></th></tr></thead>
   <tbody><tr v-for="row in rows" :key="row.subscriptionId">
    <td><input type="checkbox" v-model="selected" :value="row.subscriptionId" :aria-label="row.displayName"></td>
    <td><span class="status" :class="effectiveStatus(row)==='active'&&row.quotaState==='normal'?'status-ok':'status-offline'" :title="state(row)"><span class="status-dot" aria-hidden="true"></span></span>
     <a href="#" @click.prevent="openDetail(row)"><strong>{{row.displayName}}</strong></a> <small>({{row.planName}})</small>
     <small v-if="row.quotaState&&row.quotaState!=='normal'" class="subscription-quota">{{t('Cần kiểm tra hạn mức','Review quotas')}}</small></td>
    <td>{{row.customerName||row.tenantId}}</td><td>{{date(row.createdUtc||row.startsUtc)}}</td>
    <td>{{row.endsUtc?date(row.endsUtc):t('Chưa đặt','Not set')}}</td>
    <td><a href="#" @click.prevent="$emit('manage',row)">{{t('Quản lý trong bảng điều khiển khách hàng','Manage in customer panel')}}</a></td>
   </tr><tr v-if="!rows.length"><td colspan="6">{{listBusy?t('Đang tải…','Loading…'):t('Chưa có thuê bao phù hợp.','No matching subscriptions.')}}</td></tr></tbody>
  </table></div>
  <div class="domain-pagination">
   <span>{{total}} {{t('thuê bao','subscriptions')}} · {{t('Trang','Page')}} {{page}}/{{pagination}}</span>
   <label>{{t('Mỗi trang','Per page')}}<select v-model.number="size" :disabled="listBusy" @change="browse(true)"><option :value="10">10</option><option :value="25">25</option><option :value="100">100</option></select></label>
   <button type="button" class="language" :disabled="listBusy||page===1" @click="move(-1)">{{t('Trước','Previous')}}</button>
   <button type="button" class="language" :disabled="listBusy||page>=pagination" @click="move(1)">{{t('Sau','Next')}}</button>
  </div>
  <div v-if="dialog" class="onboarding-step">
   <h3>{{dialog.status==='active'?t('Tạm ngưng thuê bao','Suspend subscription'):t('Kích hoạt thuê bao','Activate subscription')}} · {{dialog.displayName}}</h3>
   <p>{{t('Thao tác có thể xếp hàng thay đổi trạng thái IIS cho các website thuộc thuê bao này.','This can queue IIS state changes for websites in this subscription.')}}</p>
   <p v-if="statusError" role="alert">{{statusError}}</p>
   <div class="actions"><button type="button" :disabled="saving" @click="changeStatus">{{t('Xác nhận','Confirm')}}</button>
   <button type="button" class="language" :disabled="saving" @click="dialog=null">{{t('Hủy','Cancel')}}</button></div>
  </div>
  </template>
  <template v-else>
   <nav class="plesk-crumb"><a href="#" @click.prevent="closeDetail">{{t('Thuê bao','Subscriptions')}}</a> / {{detail.displayName}}</nav>
   <div class="customer-heading"><div><h2>{{detail.displayName}}</h2><p>{{detail.planName}} · {{detail.customerName||detail.tenantId}}</p></div>
    <div class="actions"><button type="button" class="language" @click="$emit('manage',detail)">{{t('Quản lý trong bảng điều khiển khách hàng','Manage in customer panel')}}</button>
    <button type="button" class="language" @click="closeDetail">{{t('Quay lại danh sách','Back to list')}}</button></div></div>
   <div class="plesk-tabs" role="tablist">
    <button type="button" role="tab" :aria-selected="tab==='websites'" :class="{chosen:tab==='websites'}" @click="tab='websites'">{{t('Website & Miền','Websites & Domains')}}</button>
    <button v-for="x in siteTools.filter(i=>['files','databases'].includes(i[0]))" :key="x[0]" type="button" role="tab" :aria-selected="tab===x[0]" :class="{chosen:tab===x[0]}" @click="tab=x[0]">{{t(x[1],x[2])}}</button>
    <button type="button" role="tab" :aria-selected="tab==='stats'" :class="{chosen:tab==='stats'}" @click="tab='stats'">{{t('Thống kê','Statistics')}}</button>
    <button v-for="x in pendingTabs" :key="x[0]" type="button" role="tab" disabled :title="t('Chưa hỗ trợ','Not supported yet')">{{t(x[1],x[2])}}</button>
   </div>
   <div class="plesk-detail">
    <div class="plesk-main">
     <p v-if="sitesError" role="alert">{{sitesError}}</p>
     <template v-if="tab==='stats'"><UsagePanel :key="detail.subscriptionId" :tenant="detail.tenantId||tenant" :token="token" :subscriptions="[detail]" :lang="lang" detailed/></template>
     <template v-else>
      <p v-if="sitesBusy">{{t('Đang tải…','Loading…')}}</p>
      <p v-else-if="!sites.length">{{t('Thuê bao này chưa có website.','This subscription has no websites yet.')}}</p>
      <article v-for="w in sites" :key="w.siteId" class="domain-card">
       <h3>{{w.hostname}}</h3><small>{{w.siteName}} · {{w.serverId}} · {{stateLabel(w.leaseExpired?'expired':w.jobState,lang)}}</small>
       <div class="domain-tools">
        <button v-for="x in siteTools.filter(i=>tab==='websites'||i[0]===tab)" :key="x[0]" type="button" class="language" @click="$emit('open-site',detail,x[0],w.siteId)">{{t(x[1],x[2])}}</button>
       </div>
      </article>
     </template>
    </div>
    <aside class="plesk-side onboarding-step">
     <h3>{{t('Thông tin thuê bao','Subscription info')}}</h3>
     <dl>
      <dt>{{t('Trạng thái','Status')}}</dt><dd>{{detailStatus}}</dd>
      <dt>{{t('Gói dịch vụ','Plan')}}</dt><dd>{{detail.planName}} · {{detail.planCode}}</dd>
      <dt>{{t('Máy chủ','Server')}}</dt><dd>{{detail.serverId||'—'}}</dd>
      <dt>{{t('Ngày cài đặt','Setup date')}}</dt><dd>{{date(detail.createdUtc||detail.startsUtc)}}</dd>
      <dt>{{t('Ngày hết hạn','Expiry date')}}</dt><dd>{{detail.endsUtc?date(detail.endsUtc):t('Chưa đặt','Not set')}}</dd>
     </dl>
    </aside>
   </div>
  </template>
 </section>`
};
