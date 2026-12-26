import { computed, onMounted, onUnmounted, ref, watch } from 'vue';
import { explain, stateLabel } from './feedback.js';
import UsagePanel from './UsagePanel.js';
import SubUsers from './SubUsers.js';
import ToolTiles from './ToolTiles.js';

const statuses = {
 active:['Hoạt động','Active'], suspended:['Tạm ngưng','Suspended'],
 expired:['Đã hết hạn','Expired'], cancelled:['Đã hủy','Cancelled']
};
const effectiveStatus = row => row.status === 'active' && row.endsUtc &&
 Date.parse(row.endsUtc) <= Date.now() ? 'expired' : row.status;

export const violationLabel = {
 websites:['Số website','Websites'], diskMb:['Dung lượng đĩa (MB)','Disk (MB)'],
 bandwidthMbMonth:['Băng thông tháng (MB)','Monthly bandwidth (MB)'],
 databasesPerSite:['CSDL mỗi website','Databases per site'], backupSetsPerSite:['Bản sao lưu mỗi website','Backup sets per site']
};
export const outcomeLabel = {
 wouldChange:['Sẽ được đổi','Will change'], changed:['Đã đổi gói','Plan changed'], unchanged:['Đã dùng gói này','Already on this plan'],
 belowUsage:['Từ chối: giới hạn gói mới thấp hơn mức đang dùng','Rejected: new plan limits are below current usage'],
 planUnavailable:['Gói không còn khả dụng','Plan is no longer available'], notFound:['Không tìm thấy thuê bao','Subscription not found'],
 conflict:['Xung đột (thuê bao đã hủy hoặc vừa thay đổi)','Conflict (cancelled or just changed)'], error:['Lỗi','Error']
};

export default {
 components:{UsagePanel,SubUsers,ToolTiles},
 props:{token:String,lang:String,principal:Object,tenant:String},
 emits:['tenant','manage','open-site'],
 setup(props,{emit}) {
  const admin = computed(() => props.principal?.role === 'Admin');
  const rows = ref([]), tenantRows = ref([]), total = ref(0), page = ref(1), size = ref(25);
  const search = ref(''), appliedSearch = ref(''), filter = ref('');
  const emptyFilters = () => ({name:'',planId:'',usage:'',removal:'',provider:'',subscriber:''});
  const adv = ref(emptyFilters()), appliedAdv = ref(emptyFilters()), filterPlans = ref([]);
  const advCount = computed(() => Object.values(appliedAdv.value).filter(Boolean).length);
  const hasQuota = row => (row.quotaState ?? 'normal') !== 'normal';
  const listBusy = ref(false), saving = ref(false), optionsBusy = ref(false);
  const error = ref(''), formError = ref(''), notice = ref(''), statusError = ref('');
  const formOpen = ref(false), dialog = ref(null), usage = ref(null);
  const tenants = ref([]), plans = ref([]);
  const target = ref(''), planId = ref(''), name = ref(''), expiration = ref('');
  const externalSource = ref(''), externalId = ref('');
  const method = ref(''), customize = ref(false), domainName = ref('');
  const selected = ref([]), detail = ref(null), tab = ref('websites');
  const sites = ref([]), sitesBusy = ref(false), sitesError = ref('');
  const planOpen = ref(false), planStep = ref('form'), planChoice = ref(''), planBusy = ref(false);
  const planError = ref(''), planResults = ref([]), planList = ref([]);
  const ownerOpen = ref(false), ownerChoice = ref(''), ownerSearch = ref(''), ownerBusy = ref(false), ownerError = ref(''), ownerList = ref([]), ownerEnabled = ref(false), ownerResults = ref([]);
  const removeOpen = ref(false), removeConfirm = ref(false), removeBusy = ref(false), removeError = ref(''), removeSites = ref({});
  const removeResults = ref([]);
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
    (!appliedAdv.value.name||String(row.displayName||'').toLocaleLowerCase().includes(appliedAdv.value.name.toLocaleLowerCase())) &&
    (!appliedAdv.value.planId||row.planId===appliedAdv.value.planId) &&
    (!appliedAdv.value.usage||(appliedAdv.value.usage==='over')===hasQuota(row)) &&
    (!appliedAdv.value.removal||(appliedAdv.value.removal==='removing')===!!row.removalState) &&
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
     for (const [key,value] of Object.entries(appliedAdv.value)) if (value) params.set(key,value);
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
   if (reset) { appliedSearch.value=search.value.trim(); appliedAdv.value={...adv.value}; page.value=1; }
   usage.value=null; selected.value=[];
   if (admin.value) load();
   else sliceTenant();
  }
  function move(step) { page.value+=step; browse(); }
  onMounted(() => {
   if (!admin.value && !props.tenant && props.principal?.tenants?.length===1) emit('tenant',props.principal.tenants[0]);
   else load();
   if (admin.value) request('/api/v1/admin/service-plans').then(list => { filterPlans.value=list; }).catch(() => {});
  });
  watch(() => props.tenant, () => {
   if (!admin.value) { page.value=1; rows.value=[]; tenantRows.value=[]; usage.value=null; load(); }
  });


  const siteTools = [
   ['files','Các tập tin','Files'],['databases','Cơ sở dữ liệu','Databases'],['transfer','FTP / SFTP','FTP / SFTP'],
   ['backup','Sao lưu','Backup'],['scheduled','Tác vụ định kỳ','Scheduled tasks'],
   ['redirects','Chuyển hướng','Redirects'],['protected','Thư mục có mật khẩu','Protected folders'],['github','GitHub','GitHub']
  ];
  const pendingTabs = [['mail','Thư','Mail'],['accounts','Tài khoản','Accounts'],
   ['wordpress','WordPress','WordPress'],['seo','SEO','SEO']];
  const allSelected = computed(() => rows.value.length>0 && rows.value.every(r => selected.value.includes(r.subscriptionId)));
  const selectedRows = computed(() => rows.value.filter(r => selected.value.includes(r.subscriptionId)));

  const newPlan = computed(() => planList.value.find(p => p.planId===planChoice.value) ?? null);
  const hasSelection = computed(() => admin.value && selectedRows.value.length>0);
  const applicable = computed(() => planResults.value.filter(r => r.outcome==='wouldChange').length);
  const removalLabels = {queued:['Đang xóa (đã xếp lịch)','Removing (scheduled)'],running:['Đang xóa','Removing'],
   waitingData:['Đang xóa: chờ xóa dữ liệu','Removing: waiting for data deletion'],needsAttention:['Xóa lỗi, cần xử lý','Removal needs attention']};
  function removalText(row) { return t(...(removalLabels[row.removalState]??['Đang xóa','Removing'])); }
  function rowName(id) { return rows.value.find(r => r.subscriptionId===id)?.displayName ?? id; }
  function outcomeText(r) { return t(...(outcomeLabel[r.outcome] ?? outcomeLabel.error)); }
  function violationText(v) { return t(...violationLabel[v.resource] ?? [v.resource,v.resource])+': '+v.used+' > '+v.limit; }
  async function openPlanDialog() {
   if (!hasSelection.value||planBusy.value) return;
   planOpen.value=true; planStep.value='form'; planChoice.value=''; planError.value=''; planResults.value=[]; notice.value='';
   planBusy.value=true;
   try { planList.value=(await request('/api/v1/admin/service-plans')).filter(item=>item.enabled); }
   catch(e) { if (!scope.signal.aborted) planError.value=explain(e,props.lang); }
   finally { planBusy.value=false; }
  }
  function closePlanDialog() { if (!planBusy.value) planOpen.value=false; }
  async function callChangePlan(dryRun) {
   planBusy.value=true; planError.value='';
   try {
    const data = await request('/api/v1/admin/subscriptions/change-plan',{method:'POST',
     body:{planId:planChoice.value,subscriptionIds:selectedRows.value.map(r=>r.subscriptionId),dryRun}});
    planResults.value = data.results;
    return true;
   } catch(e) {
    if (!scope.signal.aborted) planError.value=explain(e,props.lang);
    return false;
   } finally { planBusy.value=false; }
  }
  async function reviewPlan() {
   if (!planChoice.value||!hasSelection.value||planBusy.value) return;
   if (await callChangePlan(true)) planStep.value='confirm';
  }
  async function applyPlan() {
   if (planStep.value!=='confirm'||!applicable.value||planBusy.value) return;
   if (await callChangePlan(false)) {
    planStep.value='result';
    const done=planResults.value.filter(r=>r.outcome==='changed').length;
    notice.value=t('Đã đổi gói cho ','Changed plan for ')+done+'/'+planResults.value.length+t(' thuê bao.',' subscriptions.');
    await load();
   }
  }
  async function openOwnerDialog() {
   if (!hasSelection.value||ownerBusy.value) return;
   ownerOpen.value=true; ownerChoice.value=''; ownerSearch.value=''; ownerError.value=''; ownerBusy.value=true;
   ownerResults.value=[]; ownerEnabled.value=false;
   try { ownerEnabled.value=(await request('/api/v1/admin/subscriptions/owner-change')).enabled===true; ownerList.value=await request('/api/v1/admin/tenants'); }
   catch(e) { if (!scope.signal.aborted) ownerError.value=explain(e,props.lang); }
   finally { ownerBusy.value=false; }
  }
  async function applyOwner() {
   if (!ownerEnabled.value||!ownerChoice.value||ownerBusy.value||ownerResults.value.length) return;
   ownerBusy.value=true; ownerError.value=''; ownerResults.value=[];
   for (const row of selectedRows.value) {
    try {
     await request('/api/v1/admin/subscriptions/'+encodeURIComponent(row.subscriptionId)+'/change-owner',{method:'POST',body:{tenantId:ownerChoice.value,confirm:true}});
     ownerResults.value.push({id:row.subscriptionId,name:row.displayName,ok:true});
    } catch(e) { if (scope.signal.aborted) return; ownerResults.value.push({id:row.subscriptionId,name:row.displayName,ok:false,code:explain(e,props.lang)}); }
   }
   ownerBusy.value=false;
   await load();
  }
  const ownerOptions = computed(() => {
   const q=ownerSearch.value.trim().toLocaleLowerCase();
   return ownerList.value.filter(o => !q||[o.displayName,o.tenantId].some(v=>String(v||'').toLocaleLowerCase().includes(q)));
  });
  async function openRemoveDialog() {
   if (!hasSelection.value||removeBusy.value) return;
   removeOpen.value=true; removeConfirm.value=false; removeError.value=''; removeSites.value={}; removeResults.value=[]; removeBusy.value=true;
   try {
    const byTenant={};
    for (const r of selectedRows.value) {
     const tenantId=r.tenantId||props.tenant;
     byTenant[tenantId] ??= await request('/api/v1/tenants/'+encodeURIComponent(tenantId)+'/websites');
     removeSites.value={...removeSites.value,[r.subscriptionId]:byTenant[tenantId]
      .filter(w=>w.subscriptionId===r.subscriptionId&&!w.deprovisionedUtc).map(w=>w.hostname)};
    }
   } catch(e) { if (!scope.signal.aborted) removeError.value=explain(e,props.lang); }
   finally { removeBusy.value=false; }
  }
  function closeRemoveDialog() { removeOpen.value=false; removeConfirm.value=false; }
  const canRemove = computed(() => removeConfirm.value && !removeBusy.value && !removeResults.value.length && selectedRows.value.length>0);
  const removeOutcome = {
   requested:['Đã xếp lịch xóa','Removal scheduled'], alreadyRemoving:['Đang được xóa','Already being removed'],
   notFound:['Không tìm thấy thuê bao','Subscription not found'], conflict:['Đang có tác vụ chạy, thử lại sau','Jobs are running, try again later']
  };
  async function removeSubscriptions() {
   if (!canRemove.value) return;
   removeBusy.value=true; removeError.value='';
   try {
    const data=await request('/api/v1/admin/subscriptions/remove',{method:'POST',
     body:{subscriptionIds:selectedRows.value.map(r=>r.subscriptionId),confirm:true}});
    removeResults.value=data.results.map(r=>({...r,name:rows.value.find(x=>x.subscriptionId===r.subscriptionId)?.displayName??r.subscriptionId,
     message:t(...(removeOutcome[r.outcome]??['Lỗi','Error']))}));
    const ok=removeResults.value.filter(r=>r.outcome==='requested').length;
    notice.value=t('Đã xếp lịch xóa ','Scheduled removal of ')+ok+'/'+removeResults.value.length+t(' thuê bao. Việc xóa chạy từng bước, theo dõi cột trạng thái.',' subscriptions. Removal runs step by step; watch the status column.');
    await load();
   } catch(e) { if (!scope.signal.aborted) removeError.value=explain(e,props.lang); }
   finally { removeBusy.value=false; }
  }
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
    formOpen.value=false; search.value=''; filter.value=''; adv.value=emptyFilters();
    await loadFirst();
    const row=rows.value.find(r=>r.displayName===created&&r.tenantId===target.value);
    if (customize.value&&row) await openDetail(row);
   } catch(e) {
    if (!scope.signal.aborted) formError.value=explain(e,props.lang);
   } finally { saving.value=false; }
  }
  async function loadFirst() { appliedSearch.value=search.value.trim(); appliedAdv.value={...adv.value}; page.value=1; await load(); }
  function resetFilters() { search.value=''; filter.value=''; adv.value=emptyFilters(); browse(true); }
  const statusMenu = ref(false), statusResults = ref([]);
  function chooseStatus(next) {
   statusMenu.value=false;
   if (!hasSelection.value||saving.value||!['active','suspended'].includes(next)) return;
   dialog.value={next,rows:selectedRows.value.map(r=>({subscriptionId:r.subscriptionId,displayName:r.displayName,status:effectiveStatus(r)}))};
   statusError.value=''; statusResults.value=[];
  }
  function statusFailure(e) {
   return e.message==='HTTP 409'
    ? t('Chưa thể đổi trạng thái. Kiểm tra tác vụ đang chạy, ngày hết hạn và hạn mức.','Cannot change yet. Check running jobs, expiry and quotas.')
    : explain(e,props.lang);
  }
  async function changeStatus() {
   if (!dialog.value||saving.value||statusResults.value.length) return;
   const {next,rows:targets}=dialog.value;
   saving.value=true;statusError.value='';notice.value='';
   const results=[];
   try {
    for (const row of targets) {
     if (!['active','suspended'].includes(row.status)) {
      results.push({subscriptionId:row.subscriptionId,displayName:row.displayName,outcome:'skipped',
       message:t('Bỏ qua: thuê bao đã hết hạn hoặc đã hủy','Skipped: expired or cancelled')}); continue;
     }
     if (row.status===next) {
      results.push({subscriptionId:row.subscriptionId,displayName:row.displayName,outcome:'unchanged',
       message:t('Đã ở trạng thái này','Already in this status')}); continue;
     }
     try {
      await request('/api/v1/admin/subscriptions/'+encodeURIComponent(row.subscriptionId)+'/status',{method:'PUT',body:{status:next}});
      results.push({subscriptionId:row.subscriptionId,displayName:row.displayName,outcome:'changed',message:t('Thành công','Success')});
      const live=rows.value.find(r=>r.subscriptionId===row.subscriptionId);
      if (live) live.status=next;
     } catch(e) {
      if (scope.signal.aborted) return;
      results.push({subscriptionId:row.subscriptionId,displayName:row.displayName,outcome:'failed',message:statusFailure(e)});
     }
    }
    statusResults.value=results;
    const ok=results.filter(r=>r.outcome==='changed').length;
    notice.value=t('Đã đổi trạng thái ','Changed status of ')+ok+'/'+results.length+t(' thuê bao. Theo dõi tác vụ IIS ở mục Website.',' subscriptions. Track IIS jobs under Websites.');
    await load();
   } finally { saving.value=false; }
  }
  function closeStatusDialog() { if (!saving.value) { dialog.value=null; statusResults.value=[]; } }

  return {admin,rows,total,page,size,search,filter,adv,advCount,filterPlans,resetFilters,pagination,listBusy,saving,optionsBusy,
   error,formError,notice,statusError,formOpen,dialog,usage,tenants,plans,target,planId,name,expiration,
   externalSource,externalId,method,customize,domainName,selected,detail,tab,sites,sitesBusy,sitesError,siteTools,pendingTabs,allSelected,selectedRows,toggleAll,openDetail,closeDetail,detailStatus,stateLabel,t,state,date,effectiveStatus,statuses,load,browse,move,openForm,create,chooseStatus,changeStatus,statusMenu,statusResults,closeStatusDialog,
   planOpen,planStep,planChoice,planBusy,planError,planResults,planList,newPlan,hasSelection,applicable,rowName,removalText,outcomeText,violationText,openPlanDialog,closePlanDialog,reviewPlan,applyPlan,
   removeOpen,removeConfirm,removeBusy,removeError,removeSites,removeResults,canRemove,removeSubscriptions,openRemoveDialog,closeRemoveDialog,
   ownerOpen,ownerChoice,ownerSearch,ownerBusy,ownerError,ownerOptions,openOwnerDialog,ownerEnabled,ownerResults,applyOwner};
 },
template:`<section class="customer-page subscriptions-page">
  <template v-if="!detail">
  <nav class="plesk-crumb">{{t('Thuê bao','Subscriptions')}}</nav>
  <div class="customer-heading">
   <div><h2>{{t('Thuê bao','Subscriptions')}}</h2><p>{{t('Thuê bao là gói hosting gắn với một khách hàng. Mở thuê bao để quản lý website, tập tin, cơ sở dữ liệu và thống kê.','A subscription is a hosting plan owned by a customer. Open one to manage websites, files, databases and statistics.')}}</p></div>
  </div>
  <div class="plesk-toolbar actions">
   <button v-if="admin" type="button" :disabled="saving||optionsBusy||formOpen||listBusy" @click="openForm">+ {{t('Thêm thuê bao','Add subscription')}}</button>
   <button v-if="admin" type="button" class="language" data-action="change-plan" :disabled="saving||planBusy||!hasSelection" :title="hasSelection?'':t('Chọn ít nhất một thuê bao','Select at least one subscription')" @click="openPlanDialog">{{t('Thay đổi gói dịch vụ','Change plan')}}</button>
   <button v-else type="button" class="language" disabled :title="t('Chỉ quản trị viên','Administrators only')">{{t('Thay đổi gói dịch vụ','Change plan')}}</button>
   <button type="button" class="language" data-action="change-owner" :disabled="!admin||saving||ownerBusy||!hasSelection" :title="admin?(hasSelection?'':t('Chọn ít nhất một thuê bao','Select at least one subscription')):t('Chỉ quản trị viên','Administrators only')" @click="openOwnerDialog">{{t('Thay đổi người đăng ký','Change subscriber')}}</button>
   <span v-if="admin" class="status-menu" style="position:relative;display:inline-block">
    <button type="button" class="language" data-action="set-status" aria-haspopup="menu" :aria-expanded="statusMenu" :disabled="saving||!hasSelection" :title="hasSelection?t('Thay đổi trạng thái của thuê bao thành Hoạt động hoặc Đã đình chỉ','Change the subscription status to Active or Suspended'):t('Chọn ít nhất một thuê bao','Select at least one subscription')" @click="statusMenu=!statusMenu">{{t('Đặt trạng thái','Set status')}}<span aria-hidden="true"> ▾</span></button>
    <ul v-if="statusMenu" role="menu" class="status-menu-list" style="position:absolute;z-index:5;margin:0;padding:4px 0;list-style:none;background:#fff;border:1px solid #ccc">
     <li role="none"><button type="button" role="menuitem" class="language" data-status="suspended" @click="chooseStatus('suspended')">{{t('Đã đình chỉ','Suspended')}}</button></li>
     <li role="none"><button type="button" role="menuitem" class="language" data-status="active" @click="chooseStatus('active')">{{t('Hoạt động','Active')}}</button></li>
    </ul></span>
   <button v-if="admin" type="button" class="language" data-action="remove" :disabled="saving||removeBusy||!hasSelection" :title="hasSelection?'':t('Chọn ít nhất một thuê bao','Select at least one subscription')" @click="openRemoveDialog">{{t('Gỡ bỏ','Remove')}}</button>
   <button v-else type="button" class="language" disabled :title="t('Chỉ quản trị viên','Administrators only')">{{t('Gỡ bỏ','Remove')}}</button>
   <button type="button" class="language" :disabled="listBusy||saving" @click="load">{{t('Làm mới','Refresh')}}</button>
  </div>
  <div v-if="planOpen" class="plesk-drawer-backdrop" data-dialog="change-plan" @click.self="closePlanDialog">
  <form class="plesk-drawer onboarding-step" @submit.prevent="planStep==='form'?reviewPlan():planStep==='confirm'?applyPlan():closePlanDialog()">
   <nav class="plesk-crumb">{{t('Trang chủ','Home')}} &gt; {{t('Thuê bao','Subscriptions')}}</nav>
   <h3>{{t('Thay đổi gói dịch vụ và các phần mở rộng liên quan đến thuê bao','Change service plan and related add-ons for subscriptions')}}</h3>
   <template v-if="planStep==='form'">
    <p>{{t('Thuê bao đã chọn','Selected subscriptions')}}: <strong>{{selectedRows.map(r=>r.displayName).join(', ')}}</strong></p>
    <fieldset :disabled="planBusy"><legend>{{t('Gói dịch vụ','Service plan')}}</legend>
     <p>{{t('Chọn gói khác để chuyển thuê bao sang gói đó. Chọn "Không có" để tách thuê bao khỏi gói và chuyển sang "Tùy biến".','Choose another plan to switch the subscriptions to it. "None" detaches them from plans and makes them Custom.')}}</p>
     <label>{{t('Gói dịch vụ mới','New service plan')}} *<select v-model="planChoice" data-field="plan">
      <option value="">{{t('không có thay đổi','no change')}}</option>
      <option v-for="p in planList" :key="p.planId" :value="p.planId">{{p.displayName}} · {{p.planCode}}</option>
      <option value="__none" disabled>{{t('Không có (chưa hỗ trợ)','None (not supported yet)')}}</option>
     </select></label>
     <small>{{t('"Không có"/Tùy biến chưa hỗ trợ: mỗi thuê bao luôn gắn với một gói để áp dụng hạn mức.','"None"/Custom is not supported: every subscription stays tied to a plan so quotas apply.')}}</small>
    </fieldset>
    <fieldset disabled><legend>{{t('Các gói mở rộng','Add-on plans')}}</legend>
     <p>{{t('Thêm hoặc hủy gói mở rộng (ví dụ Presence Builder) chưa được hỗ trợ vì chưa có API.','Adding or cancelling add-on plans (e.g. Presence Builder) is not supported yet: there is no API.')}}</p>
    </fieldset>
   </template>
   <template v-else>
    <div v-if="newPlan" data-role="plan-limits"><h4>{{t('Giới hạn của gói mới','New plan limits')}}: {{newPlan.displayName}}</h4>
     <p>{{t('Website','Websites')}}: {{newPlan.maxWebsites}} · {{t('Đĩa','Disk')}}: {{newPlan.diskQuotaMb}} MB · {{t('Băng thông','Bandwidth')}}: {{newPlan.bandwidthQuotaMbMonth}} MB/{{t('tháng','month')}} · {{t('CSDL/website','DB/site')}}: {{newPlan.maxDatabasesPerSite}} · {{t('Sao lưu/website','Backups/site')}}: {{newPlan.maxBackupSetsPerSite}}</p>
     <p v-if="planStep==='confirm'">{{t('Hạn mức đĩa và băng thông áp dụng cho các thuê bao được đổi; hạn mức đĩa (FSRM) được đồng bộ lại ở lần báo cáo kế tiếp của máy chủ.','Disk and bandwidth quotas apply to changed subscriptions; the FSRM disk quota is re-synced at the next server report.')}}</p></div>
    <div class="table-wrap"><table><thead><tr><th>{{t('Thuê bao','Subscription')}}</th><th>{{t('Gói','Plan')}}</th><th>{{t('Kết quả','Result')}}</th></tr></thead>
     <tbody><tr v-for="r in planResults" :key="r.subscriptionId" :data-outcome="r.outcome">
      <td>{{rowName(r.subscriptionId)}}</td><td>{{r.fromPlanCode||'—'}} → {{r.toPlanCode||'—'}}</td>
      <td>{{outcomeText(r)}}<ul v-if="r.violations&&r.violations.length"><li v-for="v in r.violations" :key="v.resource">{{violationText(v)}}</li></ul></td></tr></tbody></table></div>
   </template>
   <p v-if="planError" role="alert">{{planError}}</p>
   <p v-if="planBusy" role="status">{{t('Đang xử lý…','Working…')}}</p>
   <p><small>* {{t('Các trường bắt buộc','Required fields')}}</small></p>
   <div class="actions">
    <button v-if="planStep==='form'" :disabled="planBusy||!planChoice">OK</button>
    <button v-else-if="planStep==='confirm'" :disabled="planBusy||!applicable">{{t('Xác nhận đổi gói','Confirm plan change')}} ({{applicable}})</button>
    <button type="button" class="language" :disabled="planBusy" @click="planStep==='confirm'?planStep='form':closePlanDialog()">{{planStep==='result'?t('Đóng','Close'):planStep==='confirm'?t('Quay lại','Back'):t('Hủy','Cancel')}}</button>
   </div>
  </form></div>
  <div v-if="removeOpen" class="plesk-drawer-backdrop" data-dialog="remove" @click.self="closeRemoveDialog">
  <form class="plesk-drawer onboarding-step" role="alertdialog" @submit.prevent>
   <h3>{{selectedRows.length===1?t('Bạn có chắc muốn gỡ bỏ thuê bao ','Remove subscription ')+selectedRows[0].displayName+t(' không?','?'):t('Bạn có chắc muốn gỡ bỏ '+selectedRows.length+' thuê bao đã chọn không?','Remove the '+selectedRows.length+' selected subscriptions?')}}</h3>
   <p v-if="removeBusy" role="status">{{t('Đang tải danh sách miền…','Loading domains…')}}</p>
   <template v-for="r in selectedRows" :key="r.subscriptionId">
    <div v-if="(removeSites[r.subscriptionId]||[]).length"><p>{{t('Các miền sau cũng sẽ bị xóa theo','These domains will also be deleted')}} ({{r.displayName}}):</p>
     <ul><li v-for="h in removeSites[r.subscriptionId]" :key="h">{{h}}</li></ul></div>
   </template>
   <p>⚠ {{t('Nếu xóa một thuê bao, bạn sẽ không thể khôi phục lại được, do đó chúng tôi cần bạn xác nhận để tiến hành.','A removed subscription cannot be restored, so we need your confirmation.')}}</p>
   <label class="check"><input type="checkbox" v-model="removeConfirm" :disabled="removeBusy"> {{t('Tôi xác nhận tôi muốn xóa các thuê bao được chọn.','I confirm I want to delete the selected subscriptions.')}}</label>
   <p data-role="remove-note">{{t('Thuê bao bị đình chỉ ngay, sau đó hệ thống gỡ IIS từng website theo lịch (mỗi lần một bước, cách nhau vài phút). Việc xóa dữ liệu (tập tin, CSDL, FTP, sao lưu) chưa được bật nên thuê bao sẽ dừng ở trạng thái "chờ xóa dữ liệu".','The subscription is suspended at once, then IIS is removed per website on a schedule (one step at a time, minutes apart). Deleting data (files, databases, FTP, backups) is not enabled yet, so the subscription stops at "waiting for data deletion".')}}</p>
   <div v-if="removeResults.length" class="table-wrap"><table><tbody><tr v-for="r in removeResults" :key="r.subscriptionId" :data-outcome="r.outcome"><td>{{r.name}}</td><td>{{r.message}}</td></tr></tbody></table></div>
   <p v-if="removeError" role="alert">{{removeError}}</p>
   <div class="actions"><button type="button" data-action="confirm-remove" :disabled="!canRemove" @click="removeSubscriptions">{{t('Có, gỡ bỏ','Yes, remove')}}</button>
    <button type="button" class="language" autofocus @click="closeRemoveDialog">{{removeResults.length?t('Đóng','Close'):t('Không','No')}}</button></div>
  </form></div>
  <div v-if="ownerOpen" class="plesk-drawer-backdrop" data-dialog="change-owner" @click.self="ownerOpen=false">
  <form class="plesk-drawer onboarding-step" @submit.prevent>
   <h3>{{t('Gán lại cho thuê bao được chọn','Reassign selected subscriptions')}}</h3>
   <h4>{{t('Chủ sở hữu mới','New owner')}}</h4>
   <input v-model="ownerSearch" type="search" :aria-label="t('Tìm chủ sở hữu','Search owners')" :placeholder="t('Tìm kiếm…','Search…')" :disabled="ownerBusy">
   <label>{{t('Chủ sở hữu','Owner')}} *<select v-model="ownerChoice" :disabled="ownerBusy"><option value="">—</option>
    <option v-for="o in ownerOptions" :key="o.tenantId" :value="o.tenantId">{{o.displayName}} · {{o.tenantId}}</option></select></label>
   <h4>{{t('Thuê bao đã chọn','Selected subscriptions')}}</h4>
   <p>{{t('Tổng cộng','Total')}} {{selectedRows.length}} {{t('mục','items')}}</p>
   <div class="table-wrap"><table><thead><tr><th>{{t('Thuê bao','Subscription')}}</th><th>{{t('Chủ sở hữu hiện tại','Current owner')}}</th><th>{{t('Địa chỉ IP hiện tại','Current IP address')}}</th><th>{{t('Địa chỉ IP mới','New IP address')}}</th></tr></thead>
    <tbody><tr v-for="r in selectedRows" :key="r.subscriptionId"><td>{{r.displayName}}</td><td>{{r.customerName||r.tenantId}}</td><td>—</td><td>—</td></tr></tbody></table></div>
   <p data-role="owner-note">{{ownerEnabled?t('Chỉ đổi chủ sở hữu trong danh mục: tệp, IIS, FTP, CSDL và bản sao lưu gắn với mã thuê bao nên không bị di chuyển. Bị từ chối nếu thuê bao đang có tác vụ, đang gỡ bỏ, dùng bố cục lưu trữ cũ, trùng tên website hoặc khách hàng mới chưa được gán máy chủ.','Changes the owner in the catalog only: files, IIS, FTP, databases and backups are keyed by subscription id and are not moved. Refused while the subscription has active work, is being removed, uses the legacy storage layout, has a website name clash, or the new owner is not assigned to its server.'):t('Tính năng đổi chủ đang tắt (ESC_PANEL_SUBSCRIPTION_OWNER_CHANGE). Xem docs/subscription-owner-change.md.','Owner change is switched off (ESC_PANEL_SUBSCRIPTION_OWNER_CHANGE). See docs/subscription-owner-change.md.')}}</p>
   <ul v-if="ownerResults.length" data-role="owner-results"><li v-for="r in ownerResults" :key="r.id">{{r.name}}: {{r.ok?t('Đã đổi chủ','Owner changed'):r.code}}</li></ul>
   <p v-if="ownerError" role="alert">{{ownerError}}</p>
   <div class="actions"><button type="button" data-action="confirm-owner" :disabled="!ownerEnabled||!ownerChoice||ownerBusy||ownerResults.length>0" @click="applyOwner">{{t('Chỉ định lại','Reassign')}}</button>
    <button type="button" class="language" @click="ownerOpen=false">{{t('Hủy','Cancel')}}</button></div>
  </form></div>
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
   <button type="button" class="language" data-action="reset-filters" :disabled="listBusy" @click="resetFilters">{{t('Đặt lại','Reset')}}<span v-if="advCount"> ({{advCount}})</span></button>
   <details class="advanced-filters" data-role="advanced-filters" :open="advCount>0">
    <summary>{{t('Bộ lọc nâng cao','Advanced filters')}}</summary>
    <label>{{t('Tên thuê bao','Subscription name')}}<input v-model="adv.name" type="search" maxlength="200"></label>
    <label>{{t('Gói dịch vụ','Plan')}}<select v-model="adv.planId" :disabled="listBusy"><option value="">{{t('Tất cả','All')}}</option><option v-for="p in filterPlans" :key="p.planId" :value="p.planId">{{p.displayName}} · {{p.planCode}}</option></select></label>
    <label>{{t('Sử dụng tài nguyên','Resource usage')}}<select v-model="adv.usage" :disabled="listBusy"><option value="">{{t('Tất cả','All')}}</option><option value="within">{{t('Trong giới hạn','Within limits')}}</option><option value="over">{{t('Vượt định mức','Over limit')}}</option></select></label>
    <label>{{t('Trạng thái thuê bao','Subscription state')}}<select v-model="adv.removal" :disabled="listBusy"><option value="">{{t('Tất cả','All')}}</option><option value="none">{{t('Bình thường','Normal')}}</option><option value="removing">{{t('Đang xóa','Being removed')}}</option></select></label>
    <label v-if="admin">{{t('Nhà cung cấp (đại lý)','Provider (reseller)')}}<input v-model="adv.provider" type="search" maxlength="200"></label>
    <label v-if="admin">{{t('Người đăng ký','Subscriber')}}<input v-model="adv.subscriber" type="search" maxlength="200"></label>
    <button type="submit" class="language" :disabled="listBusy">{{t('Áp dụng bộ lọc','Apply filters')}}</button>
   </details>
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
    <td><span class="status" :class="effectiveStatus(row)==='active'&&row.quotaState==='normal'?'status-ok':'status-offline'" :title="row.removalState?removalText(row):state(row)"><span class="status-dot" aria-hidden="true"></span></span>
     <a href="#" @click.prevent="openDetail(row)"><strong>{{row.displayName}}</strong></a> <small>({{row.planName}})</small>
     <small v-if="row.removalState" class="subscription-removing" data-role="removing">{{removalText(row)}}</small>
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
  <div v-if="dialog" class="onboarding-step" data-dialog="set-status" role="alertdialog">
   <h3>{{dialog.next==='suspended'?t('Đình chỉ các thuê bao đã chọn','Suspend selected subscriptions'):t('Kích hoạt các thuê bao đã chọn','Activate selected subscriptions')}} ({{dialog.rows.length}})</h3>
   <template v-if="!statusResults.length">
    <p v-if="dialog.next==='suspended'">{{t('Đình chỉ sẽ dừng các website thuộc các thuê bao này (xếp hàng tác vụ IIS) và các tác vụ đang chờ sẽ chuyển sang cần xử lý. Khách hàng sẽ không truy cập được website cho tới khi kích hoạt lại.','Suspending stops the websites of these subscriptions (IIS jobs are queued) and queued jobs move to needs-attention. Visitors lose access until reactivated.')}}</p>
    <p v-else>{{t('Kích hoạt có thể xếp hàng tác vụ IIS để khởi động lại website của các thuê bao này.','Activating can queue IIS jobs to start the websites of these subscriptions.')}}</p>
    <ul><li v-for="r in dialog.rows" :key="r.subscriptionId">{{r.displayName}}</li></ul>
   </template>
   <div v-else class="table-wrap"><table><thead><tr><th>{{t('Thuê bao','Subscription')}}</th><th>{{t('Kết quả','Result')}}</th></tr></thead>
    <tbody><tr v-for="r in statusResults" :key="r.subscriptionId" :data-outcome="r.outcome"><td>{{r.displayName}}</td><td>{{r.message}}</td></tr></tbody></table></div>
   <p v-if="statusError" role="alert">{{statusError}}</p>
   <div class="actions"><button v-if="!statusResults.length" type="button" :disabled="saving" @click="changeStatus">{{t('Xác nhận','Confirm')}}</button>
   <button type="button" class="language" :disabled="saving" @click="closeStatusDialog">{{statusResults.length?t('Đóng','Close'):t('Hủy','Cancel')}}</button></div>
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
    <button type="button" role="tab" data-tab="users" :aria-selected="tab==='users'" :class="{chosen:tab==='users'}" @click="tab='users'">{{t('Người dùng','Users')}}</button>
    <button type="button" role="tab" :aria-selected="tab==='stats'" :class="{chosen:tab==='stats'}" @click="tab='stats'">{{t('Thống kê','Statistics')}}</button>
    <button v-for="x in pendingTabs" :key="x[0]" type="button" role="tab" disabled :title="t('Chưa hỗ trợ','Not supported yet')">{{t(x[1],x[2])}}</button>
   </div>
   <div class="plesk-detail">
    <div class="plesk-main">
     <p v-if="sitesError" role="alert">{{sitesError}}</p>
     <template v-if="tab==='stats'"><UsagePanel :key="detail.subscriptionId" :tenant="detail.tenantId||tenant" :token="token" :subscriptions="[detail]" :lang="lang" detailed/></template>
     <template v-else-if="tab==='users'"><SubUsers :key="'users'+detail.subscriptionId" :token="token" :tenant="detail.tenantId||tenant" :lang="lang"/></template>
     <template v-else>
      <p v-if="sitesBusy">{{t('Đang tải…','Loading…')}}</p>
      <p v-else-if="!sites.length">{{t('Thuê bao này chưa có website.','This subscription has no websites yet.')}}</p>
      <article v-for="w in sites" :key="w.siteId" class="domain-card">
       <h3>{{w.hostname}}</h3><small>{{w.siteName}} · {{w.serverId}} · {{stateLabel(w.leaseExpired?'expired':w.jobState,lang)}}</small>
       <ToolTiles :tools="siteTools.filter(i=>tab==='websites'||i[0]===tab)" :lang="lang" @pick="id=>$emit('open-site',detail,id,w.siteId)"/>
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
