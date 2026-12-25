import { computed, onMounted, onUnmounted, ref, watch } from 'vue';
import { explain } from './feedback.js';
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
 emits:['tenant','manage'],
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
   usage.value=null;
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

  async function openForm() {
   if (!admin.value||saving.value||optionsBusy.value) return;
   formOpen.value=true; optionsBusy.value=true; formError.value=''; notice.value='';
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
    notice.value=t('Đã tạo thuê bao ','Created subscription ')+name.value.trim();
    formOpen.value=false; search.value=''; filter.value='';
    await loadFirst();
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
   externalSource,externalId,t,state,date,effectiveStatus,statuses,load,browse,move,openForm,create,chooseStatus,changeStatus};
 },
 template:`<section class="customer-page subscriptions-page">
  <div class="customer-heading">
   <div><h2>{{t('Quản lý thuê bao','Manage subscriptions')}}</h2><p>{{t('Theo dõi gói hosting, khách hàng và thời hạn sử dụng.','Track hosting plans, customers and expiry dates.')}}</p></div>
   <div class="actions"><button v-if="admin" type="button" :disabled="saving||optionsBusy||formOpen||listBusy" @click="openForm">+ {{t('Thêm thuê bao','Add subscription')}}</button>
    <button type="button" class="language" :disabled="listBusy||saving" @click="load">{{t('Làm mới','Refresh')}}</button></div>
  </div>
  <form v-if="formOpen" class="onboarding-step" @submit.prevent="create">
   <h3>{{t('Thuê bao mới','New subscription')}}</h3>
   <fieldset :disabled="saving||optionsBusy"><legend>{{t('Khách hàng và gói dịch vụ','Customer and service plan')}}</legend>
    <div class="fields">
     <label>{{t('Khách hàng','Customer')}}<select v-model="target" required><option value="">—</option><option v-for="item in tenants" :key="item.tenantId" :value="item.tenantId">{{item.displayName}} · {{item.tenantId}}</option></select></label>
     <label>{{t('Gói dịch vụ','Service plan')}}<select v-model="planId" required><option value="">—</option><option v-for="item in plans" :key="item.planId" :value="item.planId">{{item.displayName}} · {{item.planCode}}</option></select></label>
     <label>{{t('Tên thuê bao','Subscription name')}}<input v-model.trim="name" maxlength="128" required></label>
     <label>{{t('Ngày hết hạn (tùy chọn)','Expiration date (optional)')}}<input type="date" v-model="expiration"></label>
    </div>
    <details><summary>{{t('Thông tin đối soát','External reference')}}</summary><div class="fields">
     <label>{{t('Nguồn','Source')}}<input v-model.trim="externalSource" maxlength="32" pattern="[A-Za-z0-9._\\-]+"></label>
     <label>{{t('Mã dịch vụ','Service ID')}}<input v-model.trim="externalId" maxlength="128" pattern="[A-Za-z0-9._\\-]+"></label>
    </div></details>
   </fieldset>
   <p v-if="formError" role="alert">{{formError}}</p>
   <p v-if="optionsBusy" role="status">{{t('Đang tải khách hàng và gói…','Loading customers and plans…')}}</p>
   <p v-else-if="!tenants.length||!plans.length">{{t('Cần có khách hàng và gói dịch vụ đang bật.','A customer and an enabled plan are required.')}}</p>
   <div class="actions"><button :disabled="saving||optionsBusy||!target||!planId">{{t('Tạo thuê bao','Create subscription')}}</button>
    <button type="button" class="language" :disabled="saving||optionsBusy" @click="formOpen=false">{{t('Hủy','Cancel')}}</button></div>
  </form>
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
  <div class="table-wrap customer-table"><table>
   <thead><tr><th>{{t('Thuê bao và gói dịch vụ','Subscription and plan')}}</th><th>{{t('Người đăng ký','Customer')}}</th>
    <th>{{t('Ngày tạo / bắt đầu','Created / starts')}}</th><th>{{t('Ngày hết hạn','Expires')}}</th>
    <th>{{t('Trạng thái','Status')}}</th><th>{{t('Thao tác','Actions')}}</th></tr></thead>
   <tbody><tr v-for="row in rows" :key="row.subscriptionId">
    <td><strong>{{row.displayName}}</strong><br><small>{{row.planName}} · {{row.planCode}}</small></td>
    <td>{{row.customerName||row.tenantId}}</td><td>{{date(row.createdUtc||row.startsUtc)}}</td>
    <td>{{row.endsUtc?date(row.endsUtc):t('Chưa đặt','Not set')}}</td>
    <td><span class="status" :class="effectiveStatus(row)==='active'&&row.quotaState==='normal'?'status-ok':'status-offline'"><span class="status-dot" aria-hidden="true"></span>{{state(row)}}</span>
     <small v-if="row.quotaState&&row.quotaState!=='normal'" class="subscription-quota">{{t('Cần kiểm tra hạn mức','Review quotas')}}</small></td>
    <td><div class="actions">
     <button type="button" class="language" @click="$emit('manage',row)">{{t('Quản lý website','Manage websites')}}</button>
     <button type="button" class="language" @click="usage=row">{{t('Mức sử dụng','Usage')}}</button>
     <button v-if="admin&&['active','suspended'].includes(effectiveStatus(row))" type="button" class="language" :disabled="saving" @click="chooseStatus(row)">{{row.status==='active'?t('Tạm ngưng','Suspend'):t('Kích hoạt','Activate')}}</button>
    </div></td>
   </tr><tr v-if="!rows.length"><td colspan="6">{{listBusy?t('Đang tải…','Loading…'):t('Chưa có thuê bao phù hợp.','No matching subscriptions.')}}</td></tr></tbody>
  </table></div>
  <div class="domain-pagination">
   <span>{{total}} {{t('thuê bao','subscriptions')}} · {{t('Trang','Page')}} {{page}}/{{pagination}}</span>
   <label>{{t('Mỗi trang','Per page')}}<select v-model.number="size" :disabled="listBusy" @change="browse(true)"><option :value="10">10</option><option :value="25">25</option><option :value="100">100</option></select></label>
   <button type="button" class="language" :disabled="listBusy||page===1" @click="move(-1)">{{t('Trước','Previous')}}</button>
   <button type="button" class="language" :disabled="listBusy||page>=pagination" @click="move(1)">{{t('Sau','Next')}}</button>
  </div>
  <div v-if="usage" class="onboarding-step">
   <div class="customer-heading"><h3>{{usage.displayName}}</h3><button type="button" class="language" @click="usage=null">{{t('Đóng mức sử dụng','Close usage')}}</button></div>
   <UsagePanel :key="usage.subscriptionId" :tenant="usage.tenantId||tenant" :token="token" :subscriptions="[usage]" :lang="lang" detailed/>
  </div>
  <div v-if="dialog" class="onboarding-step">
   <h3>{{dialog.status==='active'?t('Tạm ngưng thuê bao','Suspend subscription'):t('Kích hoạt thuê bao','Activate subscription')}} · {{dialog.displayName}}</h3>
   <p>{{t('Thao tác có thể xếp hàng thay đổi trạng thái IIS cho các website thuộc thuê bao này.','This can queue IIS state changes for websites in this subscription.')}}</p>
   <p v-if="statusError" role="alert">{{statusError}}</p>
   <div class="actions"><button type="button" :disabled="saving" @click="changeStatus">{{t('Xác nhận','Confirm')}}</button>
   <button type="button" class="language" :disabled="saving" @click="dialog=null">{{t('Hủy','Cancel')}}</button></div>
  </div>
 </section>`
};
