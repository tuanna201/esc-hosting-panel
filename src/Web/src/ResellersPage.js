import { computed, onMounted, onUnmounted, ref } from 'vue';
import { explain } from './feedback.js';
import { FIELD_ERRORS, PAGE_SIZES, accountsOf, customerRowsFor, filterByText, filterResellers, generatePassword, moveOwners, pageSlice, resellerPlanSupported,
 resellerRemoveSupported, resellerSubscriptionActionsSupported, sortResellers, validateReseller } from './resellers.js';
import { applyCustomerStatus, convertRequest, moveRequest, ownershipError, planCustomerStatus } from './customerActions.js';

// Admin-only reseller pages (list, detail, create). A reseller is a panel account with
// the Reseller role; its "customers" are the tenants assigned to that account. Actions the
// backend cannot do safely yet (contact profile, suspend, delete, impersonation) stay disabled.
export default {
 props: { token: String, lang: String, principal: Object },
 emits: ['assign-access', 'login-as'],
 setup(props, { emit }) {
  const t = (vi, en) => props.lang === 'vi' ? vi : en;
  const admin = computed(() => props.principal?.role === 'Admin');
  const view = ref('list'), rows = ref([]), detail = ref(null), tab = ref('domains');
  const busy = ref(false), error = ref(''), notice = ref('');
  const search = ref(''), size = ref(10), page = ref(1), sortKey = ref('username'), sortDesc = ref(false);
  const selected = ref([]), menu = ref('');
  const draft = ref(emptyDraft()), showPassword = ref(false), fieldErrors = ref({});
  // Detail view state. accounts = customer accounts (GET /customers) matched to the reseller's tenants.
  const accounts = ref([]), tenantSel = ref([]), cSearch = ref(''), cSize = ref(10), cPage = ref(1), sSearch = ref('');
  const dialog = ref(null), dialogBusy = ref(false), dialogError = ref(''), results = ref([]), moveOwner = ref('admin'), owners = ref([]);
  const scope = new AbortController();
  onUnmounted(() => scope.abort());

  function emptyDraft() { return { username: '', password: '', confirm: '' }; }
  const sizes = PAGE_SIZES;
  const filtered = computed(() => sortResellers(filterResellers(rows.value, search.value), sortKey.value, sortDesc.value));
  const view_ = computed(() => pageSlice(filtered.value, page.value, size.value));
  const selectedRows = computed(() => rows.value.filter(row => selected.value.includes(row.accountId)));
  const allChosen = computed(() => view_.value.rows.length > 0 && view_.value.rows.every(row => selected.value.includes(row.accountId)));
  const date = value => !value || !Number.isFinite(Date.parse(value)) ? '—'
   : new Intl.DateTimeFormat(props.lang === 'vi' ? 'vi-VN' : 'en-US', { dateStyle: 'long' }).format(new Date(value));
  const statusText = enabled => enabled ? t('Hoạt động', 'Active') : t('Đã tắt', 'Disabled');

  async function request(path, { method = 'GET', body } = {}) {
   const response = await fetch(path.startsWith('/api/') ? path : '/api/v1/admin' + path, {
    method, signal: scope.signal, cache: 'no-store',
    headers: { Authorization: 'Bearer ' + props.token, 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body)
   });
   if (!response.ok) throw Object.assign(Error('HTTP ' + response.status), { status: response.status });
   return response.status === 204 ? null : response.json();
  }
  async function run(work) {
   if (busy.value || !admin.value) return false;
   busy.value = true; error.value = '';
   try { await work(); return true; }
   catch (e) { if (!scope.signal.aborted) error.value = explain(e, props.lang); return false; }
   finally { if (!scope.signal.aborted) busy.value = false; }
  }
  const loadList = () => run(async () => {
   rows.value = await request('/resellers');
   selected.value = selected.value.filter(id => rows.value.some(row => row.accountId === id));
  });
  const loadDetail = id => run(async () => {
   detail.value = await request('/resellers/' + encodeURIComponent(id));
   accounts.value = await request('/customers');
   tenantSel.value = tenantSel.value.filter(tenantId => detail.value.customers.some(c => c.tenantId === tenantId));
  });
  onMounted(() => { if (admin.value) loadList(); });

  function sortBy(key) {
   if (sortKey.value === key) sortDesc.value = !sortDesc.value;
   else { sortKey.value = key; sortDesc.value = false; }
   page.value = 1;
  }
  function chooseAll(checked) {
   const ids = view_.value.rows.map(row => row.accountId);
   selected.value = checked ? [...new Set([...selected.value, ...ids])] : selected.value.filter(id => !ids.includes(id));
  }
  function setSize(value) { size.value = value; page.value = 1; }

  async function openDetail(row) {
   view.value = 'detail'; tab.value = 'domains'; detail.value = null; notice.value = ''; menu.value = '';
   accounts.value = []; tenantSel.value = []; cSearch.value = ''; sSearch.value = ''; cPage.value = 1;
   if (!await loadDetail(row.accountId)) detail.value = null;
  }
  function backToList() { view.value = 'list'; detail.value = null; error.value = ''; menu.value = ''; loadList(); }
  function openCreate() { view.value = 'create'; draft.value = emptyDraft(); fieldErrors.value = {}; showPassword.value = false; error.value = ''; notice.value = ''; }
  function generate() { const secret = generatePassword(); draft.value.password = secret; draft.value.confirm = secret; showPassword.value = true; }

  async function create() {
   fieldErrors.value = validateReseller(draft.value);
   if (Object.keys(fieldErrors.value).length) return false;
   const body = { username: draft.value.username, password: draft.value.password, role: 'Reseller' };
   const ok = await run(async () => { await request('/accounts', { method: 'POST', body }); });
   draft.value.password = ''; draft.value.confirm = ''; showPassword.value = false;
   if (ok) {
    notice.value = t('Đã tạo đại lý ', 'Reseller created: ') + draft.value.username;
    draft.value = emptyDraft(); view.value = 'list'; await loadList();
   }
   return ok;
  }

  const customerRows = computed(() => customerRowsFor(detail.value?.customers, accounts.value));
  const cFiltered = computed(() => filterByText(customerRows.value, cSearch.value, ['displayName', 'tenantId']));
  const cView = computed(() => pageSlice(cFiltered.value, cPage.value, cSize.value));
  const selectedTenants = computed(() => customerRows.value.filter(row => tenantSel.value.includes(row.tenantId) && row.accounts.length));
  const cAllChosen = computed(() => cView.value.rows.some(r => r.accounts.length) && cView.value.rows.filter(r => r.accounts.length).every(r => tenantSel.value.includes(r.tenantId)));
  const subRows = computed(() => filterByText(detail.value?.subscriptions, sSearch.value, ['displayName', 'customerName']));
  function chooseAllTenants(checked) {
   const ids = cView.value.rows.filter(r => r.accounts.length).map(r => r.tenantId);
   tenantSel.value = checked ? [...new Set([...tenantSel.value, ...ids])] : tenantSel.value.filter(id => !ids.includes(id));
  }
  function setCSize(value) { cSize.value = value; cPage.value = 1; }
  const label = row => row.customerName || row.username;

  // ---- Dialogs. Nothing is sent until the person confirms inside the dialog. ----
  function openDialog(next) { menu.value = ''; dialogError.value = ''; results.value = []; dialog.value = next; }
  function closeDialog() {
   if (dialogBusy.value) return;
   const changed = results.value.length > 0;
   dialog.value = null; results.value = []; dialogError.value = '';
   if (changed) refreshCurrent();
  }
  // Change status through the existing account enable/disable endpoint (audited, revokes sessions).
  // The backend has one flag, so "Suspend" means disabled and "Activate" means enabled.
  function openStatus(rows, next) {
   if (!admin.value || !rows.length) return false;
   openDialog({ kind: 'status', plan: planCustomerStatus(rows, next) });
   return true;
  }
  async function confirmStatus() {
   const plan = dialog.value?.plan;
   if (!plan || dialogBusy.value || results.value.length || !plan.changing.length) return false;
   dialogBusy.value = true;
   try {
    results.value = await applyCustomerStatus(plan, (id, enabled) => request('/accounts/' + encodeURIComponent(id) + '/enabled', { method: 'PUT', body: { enabled } }));
    if (results.value.every(r => r.ok)) notice.value = t('Đã cập nhật trạng thái.', 'Status updated.');
   } finally { dialogBusy.value = false; }
   return results.value.every(r => r.ok);
  }
  const statusRows = rows => rows.map(r => ({ accountId: r.accountId, enabled: r.enabled, username: r.username, customerName: r.customerName }));
  const openResellerStatus = (rows, next) => openStatus(statusRows(rows), next);
  const openCustomerStatus = next => openStatus(accountsOf(selectedTenants.value), next);

  const openToCustomer = rows => rows.length ? (openDialog({ kind: 'to-customer', rows }), true) : false;
  const openToReseller = () => selectedTenants.value.length ? (openDialog({ kind: 'to-reseller', rows: accountsOf(selectedTenants.value) }), true) : false;
  async function openMove() {
   if (!selectedTenants.value.length) return false;
   moveOwner.value = 'admin'; owners.value = [];
   openDialog({ kind: 'move', rows: accountsOf(selectedTenants.value) });
   try { owners.value = moveOwners(await request('/resellers'), detail.value?.reseller.accountId); }
   catch (e) { if (!scope.signal.aborted) dialogError.value = explain(e, props.lang); }
   return true;
  }
  const openRemove = (rows, scope = 'reseller') => rows.length ? (openDialog({ kind: 'remove', rows, scope }), true) : false;
  const accountsOfSelected = computed(() => accountsOf(selectedTenants.value));
  const statusHint = computed(() => t('Đình chỉ: tài khoản không đăng nhập được. Kích hoạt: cho phép đăng nhập lại. Cần xác nhận trước khi áp dụng.', 'Suspend blocks sign-in; Activate allows it again. You confirm before anything changes.'));
  const subHint = computed(() => t('Đại lý không sở hữu thuê bao riêng: mọi thuê bao thuộc khách hàng của đại lý. Danh sách này chỉ để xem; hãy quản lý thuê bao ở trang Thuê bao.', 'A reseller owns no subscriptions of its own: every subscription belongs to one of its customers. This list is read-only; manage subscriptions on the Subscriptions page.'));
  const planHint = computed(() => t('Chưa hỗ trợ: backend chưa có gói dịch vụ đại lý.', 'Not supported: the backend has no reseller plans.'));

  async function confirmOwnership(build) {
   if (dialogBusy.value || !admin.value) return false;
   dialogBusy.value = true; dialogError.value = '';
   try {
    const req = build(dialog.value.rows);
    await request(req.url, { method: 'POST', body: req.body });
    notice.value = t('Đã lưu thay đổi.', 'Changes saved.');
    dialog.value = null; tenantSel.value = []; selected.value = [];
    dialogBusy.value = false;
    await refreshCurrent();
    return true;
   } catch (e) {
    if (!scope.signal.aborted) dialogError.value = e.status ? ownershipError(e.status, props.lang === 'vi') : explain(e, props.lang);
    return false;
   } finally { if (!scope.signal.aborted) dialogBusy.value = false; }
  }
  const confirmMove = () => dialog.value?.kind === 'move' && moveOwner.value ? confirmOwnership(rows => moveRequest(rows, moveOwner.value)) : false;
  const confirmToReseller = () => dialog.value?.kind === 'to-reseller' ? confirmOwnership(convertRequest) : false;
  async function confirmToCustomer() {
   if (dialog.value?.kind !== 'to-customer' || dialogBusy.value) return false;
   const rows = dialog.value.rows;
   const ok = await run(async () => {
    for (const row of rows) await request('/accounts/' + encodeURIComponent(row.accountId) + '/role', { method: 'PUT', body: { role: 'Customer' } });
   });
   if (ok) {
    notice.value = t('Đã chuyển sang khách hàng.', 'Converted to customer.');
    dialog.value = null; selected.value = []; view.value = 'list'; detail.value = null; await loadList();
   } else dialogError.value = error.value;
   return ok;
  }
  // Removing a reseller deletes its customers, subscriptions and websites. No safe API exists, so the dialog is a preview.
  const confirmRemove = () => false;

  async function refreshCurrent() {
   if (view.value === 'detail' && detail.value) await loadDetail(detail.value.reseller.accountId);
   else await loadList();
  }
  function assignAccess(row) { emit('assign-access', row.accountId); }
  function loginAs(row, role) { if (row?.accountId) emit('login-as', { accountId: row.accountId, username: row.username, role }); }

  return { t, admin, view, rows, detail, tab, busy, error, notice, search, size, sizes, page, sortKey, sortDesc, selected, selectedRows, menu,
   draft, showPassword, fieldErrors, FIELD_ERRORS, filtered, pageView: view_, allChosen, date, statusText, loadList, sortBy, chooseAll, setSize,
   openDetail, backToList, openCreate, generate, create, assignAccess, loginAs,
   accounts, tenantSel, cSearch, cSize, cPage, sSearch, customerRows, cFiltered, cView, selectedTenants, cAllChosen, subRows, chooseAllTenants, setCSize, label,
   dialog, dialogBusy, dialogError, results, moveOwner, owners, closeDialog, openResellerStatus, openCustomerStatus, confirmStatus, openToCustomer, confirmToCustomer,
   openToReseller, confirmToReseller, accountsOfSelected, statusHint, subHint, planHint, openMove, confirmMove, openRemove, confirmRemove, resellerPlanSupported, resellerRemoveSupported, resellerSubscriptionActionsSupported };
 },
 template: `
<section class="resellers-page customer-page" v-if="admin">
 <p class="crumb"><button type="button" class="linklike" @click="backToList">{{t('Trang chủ','Home')}}</button> ›
  <button type="button" class="linklike" :aria-current="view==='list'?'page':undefined" @click="backToList">{{t('Đại lý','Resellers')}}</button><template v-if="view==='create'"> › {{t('Thêm đại lý','Add reseller')}}</template><template v-if="view==='detail'&&detail"> › {{detail.reseller.username}}</template></p>
 <p v-if="error" role="alert">{{error}}</p>
 <p v-if="notice" role="status">{{notice}}</p>

 <template v-if="view==='list'">
  <h2>{{t('Đại lý','Resellers')}}</h2>
  <p>{{t('Đại lý là tài khoản quản trị riêng được cấp quyền trên các khách hàng (tenant) của bạn. Tại đây bạn có thể thêm đại lý, đổi trạng thái và chuyển đại lý thành khách hàng.','Resellers are separate accounts that manage the customers (tenants) you assign to them. Add resellers, change their status or convert them to customers here.')}}</p>
  <div class="plesk-toolbar">
   <button type="button" :disabled="busy" @click="openCreate">＋ {{t('Thêm đại lý','Add reseller')}}</button>
   <button type="button" class="language" data-action="to-customer" :disabled="busy||!selectedRows.length" @click="openToCustomer(selectedRows)">{{t('Chuyển đổi sang Khách hàng','Convert to Customer')}}</button>
   <span class="menu-wrap">
    <button type="button" class="language" data-action="set-status" aria-haspopup="menu" :aria-expanded="menu==='list'" :disabled="busy||!selectedRows.length" @click="menu=menu==='list'?'':'list'">{{t('Trạng Thái Thay Đổi','Change status')}} ▾</button>
    <ul v-if="menu==='list'" class="plesk-menu" role="menu">
     <li role="none"><button type="button" role="menuitem" data-status="suspended" :title="statusHint" @click="openResellerStatus(selectedRows,'suspended')">{{t('Đình chỉ','Suspend')}}</button></li>
     <li role="none"><button type="button" role="menuitem" data-status="active" :title="statusHint" @click="openResellerStatus(selectedRows,'active')">{{t('Kích hoạt','Activate')}}</button></li>
    </ul>
   </span>
   <button type="button" class="language" data-action="remove" :disabled="busy||!selectedRows.length" @click="openRemove(selectedRows)">{{t('Gỡ bỏ','Remove')}}</button>
   <label class="plesk-search"><span class="sr-only">{{t('Tìm đại lý','Search resellers')}}</span><input v-model.trim="search" type="search" :placeholder="t('Tìm đại lý','Search resellers')" @input="page=1"></label>
  </div>
  <div class="plesk-listbar"><span>{{t('Tổng cộng','Total')}} {{filtered.length}} {{t('mục','items')}}</span>
   <span>{{t('Các mục trên mỗi trang:','Items per page:')}}
    <template v-for="n in sizes" :key="n"><button type="button" class="linklike" :aria-current="size===n?'true':undefined" @click="setSize(n)">{{n==='all'?t('Tất cả','All'):n}}</button> </template></span></div>
  <p v-if="busy&&!rows.length" role="status">{{t('Đang tải…','Loading…')}}</p>
  <div v-if="pageView.rows.length" class="table-wrap customer-table"><table>
   <thead><tr>
    <th class="chk"><input type="checkbox" :checked="allChosen" :aria-label="t('Chọn tất cả','Select all')" @change="chooseAll($event.target.checked)"></th>
    <th aria-sort="none"><button type="button" class="linklike" @click="sortBy('username')">{{t('Tên đại lý','Reseller')}} <span v-if="sortKey==='username'">{{sortDesc?'↓':'↑'}}</span></button></th>
    <th>{{t('Gói dịch vụ','Service plan')}}</th>
    <th><button type="button" class="linklike" @click="sortBy('createdUtc')">{{t('Ngày thiết đặt','Created')}} <span v-if="sortKey==='createdUtc'">{{sortDesc?'↓':'↑'}}</span></button></th>
    <th><button type="button" class="linklike" @click="sortBy('customerCount')">{{t('Khách hàng','Customers')}} <span v-if="sortKey==='customerCount'">{{sortDesc?'↓':'↑'}}</span></button></th><th></th></tr></thead>
   <tbody><tr v-for="row in pageView.rows" :key="row.accountId">
    <td class="chk"><input type="checkbox" v-model="selected" :value="row.accountId" :aria-label="row.username"></td>
    <td><span class="plesk-state" :class="row.enabled?'on':'off'" :title="statusText(row.enabled)" role="img" :aria-label="statusText(row.enabled)">{{row.enabled?'✓':'!'}}</span>
     <button type="button" class="linklike plesk-link" @click="openDetail(row)">{{row.username}}</button></td>
    <td>—</td><td>{{date(row.createdUtc)}}</td>
    <td><button type="button" class="linklike plesk-link" @click="openDetail(row)">{{row.customerCount}}</button></td>
    <td><button type="button" class="linklike plesk-link" data-action="login-as" :disabled="!row.enabled" :title="row.enabled?'':t('Tài khoản đang bị đình chỉ.','This account is suspended.')" @click="loginAs(row,'Reseller')">{{t('Đăng nhập là đại lý','Log in as reseller')}}</button></td>
   </tr></tbody></table></div>
  <p v-else-if="!busy&&!error">{{t('Chưa có đại lý phù hợp.','No matching resellers.')}}</p>
  <div v-if="pageView.pages>1" class="domain-pagination"><button type="button" class="language" :disabled="pageView.page<=1" @click="page=pageView.page-1">‹</button>
   <span>{{pageView.page}} / {{pageView.pages}}</span><button type="button" class="language" :disabled="pageView.page>=pageView.pages" @click="page=pageView.page+1">›</button></div>
 </template>

 <template v-else-if="view==='detail'">
  <p v-if="busy&&!detail" role="status">{{t('Đang tải…','Loading…')}}</p>
  <div v-if="detail" class="reseller-detail">
   <div class="reseller-main">
    <h2>{{detail.reseller.username}}</h2>
    <div class="plesk-tabs" role="tablist">
     <button v-for="item in [['domains',t('Miền','Domains')],['subscriptions',t('Thuê bao','Subscriptions')],['customers',t('Khách hàng','Customers')]]" :key="item[0]"
      type="button" role="tab" :aria-selected="tab===item[0]" :class="{active:tab===item[0]}" @click="tab=item[0]">{{item[1]}}</button>
    </div>
    <template v-if="tab==='domains'">
     <div class="plesk-toolbar">
      <button type="button" disabled :title="t('Thêm miền được thực hiện từ trang Khách hàng.','Add domains from the Customers page.')">＋ {{t('Thêm miền','Add domain')}}</button>
      <span class="menu-wrap">
       <button type="button" class="language" data-action="set-status" aria-haspopup="menu" :aria-expanded="menu==='detail'" :disabled="busy" @click="menu=menu==='detail'?'':'detail'">{{t('Đặt trạng thái','Set status')}} ▾</button>
       <ul v-if="menu==='detail'" class="plesk-menu" role="menu">
        <li role="none"><button type="button" role="menuitem" data-status="suspended" :title="statusHint" @click="openResellerStatus([detail.reseller],'suspended')">{{t('Đình chỉ','Suspend')}}</button></li>
        <li role="none"><button type="button" role="menuitem" data-status="active" :title="statusHint" @click="openResellerStatus([detail.reseller],'active')">{{t('Kích hoạt','Activate')}}</button></li>
       </ul>
      </span>
      <button type="button" class="language" data-action="remove" :disabled="busy" @click="openRemove([detail.reseller])">{{t('Gỡ bỏ','Remove')}}</button>
      <button type="button" class="language" :disabled="busy" @click="assignAccess(detail.reseller)">{{t('Cấp quyền khách hàng','Assign customer access')}}</button>
      <button type="button" class="language" data-action="to-customer" :disabled="busy" @click="openToCustomer([detail.reseller])">{{t('Chuyển đổi sang Khách hàng','Convert to Customer')}}</button>
     </div>
     <div class="table-wrap"><table v-if="detail.domains.length"><thead><tr><th>{{t('Tên miền','Domain')}}</th><th>{{t('Loại','Kind')}}</th><th>{{t('Khách hàng','Customer')}}</th></tr></thead>
      <tbody><tr v-for="d in detail.domains" :key="d.hostname"><td>{{d.hostname}}</td><td>{{d.kind}}</td><td>{{d.customerName}}</td></tr></tbody></table>
      <p v-else>{{t('Không có mục nào.','No items.')}}</p></div>
    </template>

    <template v-else-if="tab==='subscriptions'">
     <div class="plesk-toolbar" data-toolbar="subscriptions">
      <button type="button" disabled :title="subHint">＋ {{t('Thêm thuê bao','Add subscription')}}</button>
      <button type="button" class="language" disabled :title="subHint">{{t('Thay đổi gói dịch vụ','Change service plan')}}</button>
      <button type="button" class="language" disabled :title="subHint">{{t('Thay đổi người đăng ký','Change subscriber')}}</button>
      <button type="button" class="language" disabled :title="subHint">{{t('Đặt trạng thái','Set status')}} ▾</button>
      <button type="button" class="language" disabled :title="subHint">{{t('Gỡ bỏ','Remove')}}</button>
      <label class="plesk-search"><span class="sr-only">{{t('Tìm thuê bao','Search subscriptions')}}</span><input v-model.trim="sSearch" type="search" :placeholder="t('Tìm kiếm','Search')"></label>
     </div>
     <p class="notice">{{subHint}}</p>
     <div class="plesk-listbar"><span>{{t('Tổng cộng','Total')}} {{subRows.length}} {{t('mục','items')}}</span></div>
     <div class="table-wrap"><table v-if="subRows.length"><thead><tr><th>{{t('Thuê bao','Subscription')}}</th><th>{{t('Khách hàng','Customer')}}</th><th>{{t('Trạng thái','Status')}}</th><th>{{t('Hết hạn','Ends')}}</th></tr></thead>
      <tbody><tr v-for="s in subRows" :key="s.tenantId+':'+s.displayName"><td>{{s.displayName}}</td><td>{{s.customerName}}</td><td>{{s.status}}</td><td>{{date(s.endsUtc)}}</td></tr></tbody></table>
      <p v-else>{{t('Không có mục nào.','No items.')}}</p></div>
    </template>

    <template v-else>
     <div class="plesk-toolbar" data-toolbar="customers">
      <button type="button" disabled :title="t('Thêm khách hàng được thực hiện từ trang Khách hàng.','Add customers from the Customers page.')">＋ {{t('Thêm khách hàng','Add customer')}}</button>
      <button type="button" class="language" data-action="to-reseller" :disabled="busy||!selectedTenants.length" @click="openToReseller">{{t('Chuyển đổi sang Đại lý','Convert to Reseller')}}</button>
      <button type="button" class="language" data-action="move-to" :disabled="busy||!selectedTenants.length" @click="openMove">{{t('Di chuyển đến','Move to')}}</button>
      <span class="menu-wrap">
       <button type="button" class="language" data-action="set-status" aria-haspopup="menu" :aria-expanded="menu==='customers'" :disabled="busy||!selectedTenants.length" @click="menu=menu==='customers'?'':'customers'">{{t('Trạng Thái Thay Đổi','Change status')}} ▾</button>
       <ul v-if="menu==='customers'" class="plesk-menu" role="menu">
        <li role="none"><button type="button" role="menuitem" data-status="suspended" :title="statusHint" @click="openCustomerStatus('suspended')">{{t('Đình chỉ','Suspend')}}</button></li>
        <li role="none"><button type="button" role="menuitem" data-status="active" :title="statusHint" @click="openCustomerStatus('active')">{{t('Kích hoạt','Activate')}}</button></li>
       </ul>
      </span>
      <button type="button" class="language" data-action="remove" :disabled="busy||!selectedTenants.length" @click="openRemove(accountsOfSelected,'customer')">{{t('Gỡ bỏ','Remove')}}</button>
      <label class="plesk-search"><span class="sr-only">{{t('Tìm khách hàng','Search customers')}}</span><input v-model.trim="cSearch" type="search" :placeholder="t('Tìm kiếm','Search')" @input="cPage=1"></label>
     </div>
     <div class="plesk-listbar"><span>{{t('Tổng cộng','Total')}} {{cFiltered.length}} {{t('mục','items')}}</span>
      <span>{{t('Các mục trên mỗi trang:','Items per page:')}}
       <template v-for="n in sizes" :key="n"><button type="button" class="linklike" :aria-current="cSize===n?'true':undefined" @click="setCSize(n)">{{n==='all'?t('Tất cả','All'):n}}</button> </template></span></div>
     <div class="table-wrap customer-table"><table v-if="cView.rows.length"><thead><tr>
      <th class="chk"><input type="checkbox" :checked="cAllChosen" :aria-label="t('Chọn tất cả','Select all')" @change="chooseAllTenants($event.target.checked)"></th>
      <th>{{t('Tên khách hàng','Customer name')}}</th><th>{{t('Thuê bao','Subscriptions')}}</th><th>{{t('Ngày thiết đặt','Setup date')}}</th><th></th></tr></thead>
      <tbody><tr v-for="c in cView.rows" :key="c.tenantId">
       <td class="chk"><input type="checkbox" v-model="tenantSel" :value="c.tenantId" :disabled="!c.accounts.length" :aria-label="c.displayName" :title="c.accounts.length?'':t('Khách hàng chưa có tài khoản đăng nhập nên chưa thể thao tác.','This customer has no login account yet, so account actions are unavailable.')"></td>
       <td>{{c.displayName}}<small class="muted"> · {{c.tenantId}}</small></td><td>{{c.subscriptionCount}}</td><td>{{date(c.createdUtc)}}</td>
       <td><button type="button" class="linklike plesk-link" data-action="login-as" :disabled="c.accounts.length!==1||!c.accounts[0].enabled" :title="c.accounts.length===1?'':t('Cần đúng một tài khoản đăng nhập; xem trang Khách hàng.','Needs exactly one login account; use the Customers page.')" @click="loginAs(c.accounts[0],'Customer')">{{t('Đăng nhập là khách hàng','Log in as customer')}}</button></td>
      </tr></tbody></table>
      <p v-else>{{t('Không có mục nào.','No items.')}}</p></div>
     <div v-if="cView.pages>1" class="domain-pagination"><button type="button" class="language" :disabled="cView.page<=1" @click="cPage=cView.page-1">‹</button>
      <span>{{cView.page}} / {{cView.pages}}</span><button type="button" class="language" :disabled="cView.page>=cView.pages" @click="cPage=cView.page+1">›</button></div>
    </template>
   </div>
   <aside class="reseller-side">
    <section class="plesk-panel"><h3>{{t('Thông tin chung','General information')}}</h3>
     <dl><dt>{{t('Tên liên hệ','Contact name')}}</dt><dd>{{detail.reseller.username}}</dd>
      <dt>{{t('Địa chỉ email','Email address')}}</dt><dd>—</dd>
      <dt>{{t('Ngày tạo','Created')}}</dt><dd>{{date(detail.reseller.createdUtc)}}</dd>
      <dt>{{t('Trạng thái','Status')}}</dt><dd><span class="plesk-state" :class="detail.reseller.enabled?'on':'off'" aria-hidden="true">{{detail.reseller.enabled?'✓':'!'}}</span> {{statusText(detail.reseller.enabled)}}</dd>
      <dt>{{t('Mô tả của chủ sở hữu','Owner description')}}</dt><dd>—</dd></dl>
     <button type="button" class="linklike" disabled :title="t('Chưa hỗ trợ: backend chưa lưu thông tin liên hệ đại lý.','Not supported: the backend does not store reseller contact details.')">{{t('Chỉnh sửa thông tin liên hệ','Edit contact information')}}</button>
    </section>
    <section class="plesk-panel"><h3>{{t('Tài nguyên','Resources')}}</h3>
     <dl><dt>{{t('Gói dịch vụ','Service plan')}}</dt><dd data-panel="plan">{{t('Chưa có (không có gói đại lý)','None (no reseller plans)')}} <small>({{t('Đã khóa','Locked')}})</small>
       <span class="plan-links"><span class="plesk-link disabled" :title="planHint">{{t('Thay đổi gói dịch vụ','Change service plan')}}</span> | <span class="plesk-link disabled" :title="planHint">{{t('Tùy biến','Customize')}}</span> | <span class="plesk-link disabled" :title="planHint">{{t('Mở khóa và Đồng bộ','Unlock and sync')}}</span></span></dd>
      <dt>{{t('Khách hàng của đại lý','Reseller customers')}}</dt><dd>{{detail.reseller.customerCount}}</dd>
      <dt>{{t('Các thuê bao của đại lý','Reseller subscriptions')}}</dt><dd>{{detail.reseller.subscriptionCount}}</dd>
      <dt>{{t('Website','Websites')}}</dt><dd>{{detail.reseller.websiteCount}}</dd></dl>
    </section>
   </aside>
  </div>
 </template>

 <template v-else>
  <h2>{{t('Thêm đại lý mới','Add new reseller')}}</h2>
  <p>{{t('Tạo tài khoản đại lý để quản lý các khách hàng bạn gán cho họ.','Create a reseller account to manage the customers you assign to it.')}}</p>
  <form class="plesk-form" novalidate @submit.prevent="create">
   <p class="notice">{{t('Thông tin liên hệ, mô tả, gói dịch vụ và kích hoạt qua email chưa lưu được vì backend chưa có hồ sơ đại lý. Các trường đó được khóa; chỉ tên người dùng và mật khẩu được tạo.','Contact details, description, service plan and email activation cannot be stored yet because the backend has no reseller profile. Those fields are locked; only username and password are created.')}}</p>
   <fieldset disabled class="plesk-locked"><legend>{{t('Thông tin liên hệ','Contact information')}}</legend>
    <label>{{t('Tên liên hệ','Contact name')}} *<input></label>
    <label>{{t('Địa chỉ email','Email address')}} *<input type="email"></label>
    <label>{{t('Tên công ty','Company name')}}<input></label>
    <label>{{t('Số điện thoại','Phone')}}<input></label>
    <label>{{t('Địa chỉ','Address')}}<textarea rows="2"></textarea></label>
    <label>{{t('Thành phố','City')}}<input></label>
    <label>{{t('Quốc gia','Country')}}<select><option>{{t('Chưa chỉ định','Not specified')}}</option></select></label>
    <label>{{t('Thông tin bổ sung','Additional information')}}<textarea rows="3"></textarea></label>
   </fieldset>
   <fieldset disabled class="plesk-locked"><legend>{{t('Thông tin cho quản trị viên','Administrator-only information')}}</legend>
    <label>{{t('Mô tả','Description')}}<textarea rows="3"></textarea></label></fieldset>
   <fieldset :disabled="busy"><legend>{{t('Truy cập vào bảng điều khiển','Panel access')}}</legend>
    <label>{{t('Tên người dùng','Username')}} *<input v-model.trim="draft.username" required minlength="3" maxlength="64" autocomplete="off" :aria-invalid="!!fieldErrors.username"></label>
    <p v-if="fieldErrors.username" role="alert">{{FIELD_ERRORS.username[lang==='vi'?0:1]}}</p>
    <label>{{t('Mật khẩu','Password')}} *<input v-model="draft.password" :type="showPassword?'text':'password'" required minlength="12" maxlength="1024" autocomplete="new-password" :aria-invalid="!!fieldErrors.password"></label>
    <div class="actions"><button type="button" class="language" @click="generate">{{t('Khởi tạo','Generate')}}</button>
     <button type="button" class="language" @click="showPassword=!showPassword">{{showPassword?t('Ẩn','Hide'):t('Hiển thị','Show')}}</button></div>
    <p v-if="fieldErrors.password" role="alert">{{FIELD_ERRORS.password[lang==='vi'?0:1]}}</p>
    <label>{{t('Nhập lại mật khẩu','Confirm password')}} *<input v-model="draft.confirm" :type="showPassword?'text':'password'" required autocomplete="new-password" :aria-invalid="!!fieldErrors.confirm"></label>
    <p v-if="fieldErrors.confirm" role="alert">{{FIELD_ERRORS.confirm[lang==='vi'?0:1]}}</p>
    <label class="check"><input type="checkbox" disabled> {{t('Kích hoạt tài khoản bằng e-mail (chưa hỗ trợ)','Activate account by email (not supported yet)')}}</label>
   </fieldset>
   <fieldset disabled class="plesk-locked"><legend>{{t('Thuê bao','Subscription')}}</legend>
    <label>{{t('Gói dịch vụ','Service plan')}}<select><option>—</option></select></label>
    <label class="check"><input type="checkbox"> {{t('Tiếp tục tùy biến thuê bao sau khi tạo','Customize the subscription after creation')}}</label></fieldset>
   <p>* {{t('Các trường bắt buộc','Required fields')}}</p>
   <div class="actions"><button :disabled="busy">{{t('Đồng ý','OK')}}</button><button type="button" class="language" :disabled="busy" @click="backToList">{{t('Hủy bỏ','Cancel')}}</button></div>
  </form>
 </template>
 <div v-if="dialog" class="plesk-drawer-backdrop" :data-dialog="dialog.kind" @click.self="closeDialog"><form class="plesk-drawer onboarding-step" role="alertdialog" @submit.prevent>
  <template v-if="dialog.kind==='status'">
   <h3>{{dialog.plan.next==='suspended'?t('Đình chỉ các mục đã chọn','Suspend the selected accounts'):t('Kích hoạt các mục đã chọn','Activate the selected accounts')}} ({{dialog.plan.changing.length+dialog.plan.unchanged.length}})</h3>
   <p v-if="dialog.plan.next==='suspended'">{{t('Tài khoản bị đình chỉ không thể đăng nhập vào panel và các phiên đang mở bị thu hồi. Website và thuê bao không bị dừng.','Suspended accounts cannot sign in and their open sessions are revoked. Websites and subscriptions are not stopped.')}}</p>
   <p v-else>{{t('Tài khoản được kích hoạt sẽ đăng nhập lại được vào panel.','Activated accounts can sign in to the panel again.')}}</p>
   <ul><li v-for="r in dialog.plan.changing" :key="r.accountId">{{label(r)}}<span v-for="o in results.filter(x=>x.accountId===r.accountId)" :key="o.accountId"> — {{o.ok?t('Đã đổi','Changed'):t('Lỗi: ','Failed: ')+o.error}}</span></li></ul>
   <p v-if="dialog.plan.unchanged.length">{{t('Đã ở trạng thái này, bỏ qua','Already in this status, skipped')}}: {{dialog.plan.unchanged.map(label).join(', ')}}</p>
   <div class="actions"><button v-if="!results.length" type="button" data-action="confirm" :disabled="dialogBusy||!dialog.plan.changing.length" @click="confirmStatus">{{t('Xác nhận','Confirm')}}</button>
    <button type="button" class="language" :disabled="dialogBusy" @click="closeDialog">{{results.length?t('Đóng','Close'):t('Hủy','Cancel')}}</button></div>
  </template>
  <template v-else-if="dialog.kind==='to-customer'">
   <h3>{{t('Chuyển đại lý thành khách hàng','Convert resellers to customers')}}</h3>
   <ul><li v-for="r in dialog.rows" :key="r.accountId">{{r.username}}</li></ul>
   <p>{{t('Các phiên đăng nhập sẽ bị thu hồi và phân quyền khách hàng hiện tại sẽ bị xóa.','Sessions will be revoked and current customer assignments removed.')}}</p>
   <p v-if="dialogError" role="alert">{{dialogError}}</p>
   <div class="actions"><button type="button" data-action="confirm" :disabled="busy||dialogBusy" @click="confirmToCustomer">{{t('Đồng ý','OK')}}</button><button type="button" class="language" @click="closeDialog">{{t('Hủy bỏ','Cancel')}}</button></div>
  </template>
  <template v-else-if="dialog.kind==='to-reseller'">
   <h3>{{t('Đang chuyển đổi Khách hàng sang Đại lý','Converting customers to resellers')}}</h3>
   <ul><li v-for="r in dialog.rows" :key="r.accountId">{{label(r)}} — {{t('Gói: Tùy biến','Plan: Custom')}}</li></ul>
   <p>{{t('Tài khoản khách hàng sẽ trở thành tài khoản đại lý. Chỉ có gói Tùy biến: toàn bộ tài nguyên, quyền và ứng dụng của các thuê bao được giữ nguyên. Hoặc tất cả cùng đổi, hoặc không có gì thay đổi.','Customer accounts become reseller accounts. Only the Custom plan exists: all resources, permissions and apps of the subscriptions are kept. Either everything changes or nothing does.')}}</p>
   <p v-if="dialogError" role="alert">{{dialogError}}</p>
   <div class="actions"><button type="button" data-action="confirm" :disabled="dialogBusy" @click="confirmToReseller">{{t('Đồng ý','OK')}}</button><button type="button" class="language" :disabled="dialogBusy" @click="closeDialog">{{t('Hủy bỏ','Cancel')}}</button></div>
  </template>
  <template v-else-if="dialog.kind==='move'">
   <h3>{{t('Chuyển các khách hàng sang một chủ sở hữu khác','Move customers to another owner')}}</h3>
   <label>{{t('Lựa chọn một chủ sở hữu','Select an owner')}}<select v-model="moveOwner"><option value="admin">{{t('Quản trị viên','Administrator')}}</option><option v-for="o in owners" :key="o.accountId" :value="o.accountId">{{o.username}}</option></select></label>
   <ul><li v-for="r in dialog.rows" :key="r.accountId">{{label(r)}}</li></ul>
   <p>{{t('Các khách hàng sẽ được chuyển sang chủ sở hữu đã chọn. Chỉ có gói Tùy biến nên tài nguyên khả dụng được giữ nguyên.','The customers will be moved to the selected owner. Only the Custom plan exists, so available resources are kept.')}}</p>
   <p v-if="dialogError" role="alert">{{dialogError}}</p>
   <div class="actions"><button type="button" data-action="confirm" :disabled="dialogBusy||!moveOwner" @click="confirmMove">{{t('Đồng ý','OK')}}</button><button type="button" class="language" :disabled="dialogBusy" @click="closeDialog">{{t('Hủy bỏ','Cancel')}}</button></div>
  </template>
  <template v-else>
   <h3>{{t('Gỡ bỏ','Remove')}}</h3>
   <p v-if="dialog.scope==='customer'" data-role="remove-question">{{t('Bạn có chắc muốn gỡ bỏ khách hàng '+dialog.rows.map(label).join(', ')+' cùng toàn bộ thuê bao của họ không?','Remove the customer '+dialog.rows.map(label).join(', ')+' together with all their subscriptions?')}}</p>
   <p v-else data-role="remove-question">{{t('Bạn có chắc muốn gỡ bỏ tài khoản đại lý '+dialog.rows.map(label).join(', ')+' cùng toàn bộ của họ gói dịch vụ, khách hàng và thuê bao không?','Remove the reseller account '+dialog.rows.map(label).join(', ')+' together with all their service plans, customers and subscriptions?')}}</p>
   <p class="notice">{{t('Chưa khả dụng: gỡ bỏ sẽ xóa website, cơ sở dữ liệu, tệp và bản sao lưu của mọi khách hàng bên dưới. Backend chưa có API an toàn (sao lưu trước, nhật ký, xóa chậm theo lịch) nên nút xác nhận đang bị khóa và không có gì bị xóa.','Not available yet: removal would delete websites, databases, files and backups of every customer below. The backend has no safe API (backup first, audit trail, scheduled slow deletion), so confirm is locked and nothing is deleted.')}}</p>
   <div class="actions"><button type="button" class="danger" data-action="confirm-remove" :disabled="!resellerRemoveSupported" @click="confirmRemove">{{t('Có, gỡ bỏ','Yes, remove')}}</button><button type="button" class="language" data-action="cancel-remove" @click="closeDialog">{{t('Không','No')}}</button></div>
  </template>
 </form></div>
</section>`
};
