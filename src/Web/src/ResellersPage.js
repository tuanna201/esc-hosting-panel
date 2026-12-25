import { computed, onMounted, onUnmounted, ref } from 'vue';
import { explain } from './feedback.js';
import { FIELD_ERRORS, PAGE_SIZES, filterResellers, generatePassword, pageSlice, sortResellers, validateReseller } from './resellers.js';

// Admin-only reseller pages (list, detail, create). A reseller is a panel account with
// the Reseller role; its "customers" are the tenants assigned to that account. Actions the
// backend cannot do safely yet (contact profile, suspend, delete, impersonation) stay disabled.
export default {
 props: { token: String, lang: String, principal: Object },
 emits: ['assign-access'],
 setup(props, { emit }) {
  const t = (vi, en) => props.lang === 'vi' ? vi : en;
  const admin = computed(() => props.principal?.role === 'Admin');
  const view = ref('list'), rows = ref([]), detail = ref(null), tab = ref('domains');
  const busy = ref(false), error = ref(''), notice = ref('');
  const search = ref(''), size = ref(10), page = ref(1), sortKey = ref('username'), sortDesc = ref(false);
  const selected = ref([]), menu = ref('');
  const draft = ref(emptyDraft()), showPassword = ref(false), fieldErrors = ref({});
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
   const response = await fetch('/api/v1/admin' + path, {
    method, signal: scope.signal, cache: 'no-store',
    headers: { Authorization: 'Bearer ' + props.token, 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body)
   });
   if (!response.ok) throw Error('HTTP ' + response.status);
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
  const loadDetail = id => run(async () => { detail.value = await request('/resellers/' + encodeURIComponent(id)); });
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

  // enabled maps to the existing account enable/disable endpoint (audited, revokes sessions).
  async function setStatus(targets, enabled) {
   menu.value = '';
   const list = targets.filter(row => row.enabled !== enabled);
   if (!list.length) return false;
   if (!confirmAction(t('Xác nhận thay đổi trạng thái đại lý?', 'Confirm the reseller status change?'))) return false;
   const ok = await run(async () => {
    for (const row of list) await request('/accounts/' + encodeURIComponent(row.accountId) + '/enabled', { method: 'PUT', body: { enabled } });
   });
   if (ok) { notice.value = t('Đã cập nhật trạng thái.', 'Status updated.'); await refreshCurrent(); }
   return ok;
  }
  async function convert(targets) {
   if (!targets.length) return false;
   if (!confirmAction(t('Chuyển đại lý thành khách hàng? Các phiên đăng nhập sẽ bị thu hồi và phân quyền hiện tại sẽ bị xóa.',
    'Convert the reseller to a customer? Sessions will be revoked and current customer assignments removed.'))) return false;
   const ok = await run(async () => {
    for (const row of targets) await request('/accounts/' + encodeURIComponent(row.accountId) + '/role', { method: 'PUT', body: { role: 'Customer' } });
   });
   if (ok) {
    notice.value = t('Đã chuyển sang khách hàng.', 'Converted to customer.');
    selected.value = []; view.value = 'list'; detail.value = null; await loadList();
   }
   return ok;
  }
  async function refreshCurrent() {
   if (view.value === 'detail' && detail.value) { const id = detail.value.reseller.accountId; await run(async () => { detail.value = await request('/resellers/' + encodeURIComponent(id)); }); }
   else await loadList();
  }
  function confirmAction(text) { return typeof window === 'undefined' || window.confirm(text); }
  function assignAccess(row) { emit('assign-access', row.accountId); }

  return { t, admin, view, rows, detail, tab, busy, error, notice, search, size, sizes, page, sortKey, sortDesc, selected, selectedRows, menu,
   draft, showPassword, fieldErrors, FIELD_ERRORS, filtered, pageView: view_, allChosen, date, statusText, loadList, sortBy, chooseAll, setSize,
   openDetail, backToList, openCreate, generate, create, setStatus, convert, assignAccess };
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
   <button type="button" class="language" :disabled="busy||!selectedRows.length" @click="convert(selectedRows)">{{t('Chuyển đổi sang Khách hàng','Convert to customer')}}</button>
   <span class="menu-wrap">
    <button type="button" class="language" aria-haspopup="menu" :aria-expanded="menu==='list'" :disabled="busy||!selectedRows.length" @click="menu=menu==='list'?'':'list'">{{t('Trạng thái thay đổi','Change status')}} ▾</button>
    <ul v-if="menu==='list'" class="plesk-menu" role="menu">
     <li role="none"><button type="button" role="menuitem" disabled :title="t('Chưa hỗ trợ: cần trạng thái đình chỉ riêng ở backend.','Not supported: backend has no separate suspended state.')">{{t('Đã đình chỉ','Suspended')}}</button></li>
     <li role="none"><button type="button" role="menuitem" @click="setStatus(selectedRows,false)">{{t('Đã tắt','Disabled')}}</button></li>
     <li role="none"><button type="button" role="menuitem" @click="setStatus(selectedRows,true)">{{t('Hoạt động','Active')}}</button></li>
    </ul>
   </span>
   <button type="button" class="language" disabled :title="t('Chưa hỗ trợ: backend chưa có API xóa đại lý.','Not supported: the backend has no reseller delete API.')">{{t('Gỡ bỏ','Remove')}}</button>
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
    <td><span class="plesk-link disabled" :title="t('Chưa bật: đăng nhập thay đại lý cần thiết kế impersonation an toàn (MFA, nhật ký, thời hạn).','Disabled: impersonation needs a safe design (MFA, audit trail, time limit).')">{{t('Đăng nhập là đại lý','Log in as reseller')}}</span></td>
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
    <div class="plesk-toolbar">
     <button type="button" disabled :title="t('Thêm miền được thực hiện từ trang Khách hàng.','Add domains from the Customers page.')">＋ {{t('Thêm miền','Add domain')}}</button>
     <span class="menu-wrap">
      <button type="button" class="language" aria-haspopup="menu" :aria-expanded="menu==='detail'" :disabled="busy" @click="menu=menu==='detail'?'':'detail'">{{t('Đặt trạng thái','Set status')}} ▾</button>
      <ul v-if="menu==='detail'" class="plesk-menu" role="menu">
       <li role="none"><button type="button" role="menuitem" disabled :title="t('Chưa hỗ trợ: cần trạng thái đình chỉ riêng ở backend.','Not supported: backend has no separate suspended state.')">{{t('Đã đình chỉ','Suspended')}}</button></li>
       <li role="none"><button type="button" role="menuitem" @click="setStatus([detail.reseller],false)">{{t('Đã tắt','Disabled')}}</button></li>
       <li role="none"><button type="button" role="menuitem" @click="setStatus([detail.reseller],true)">{{t('Hoạt động','Active')}}</button></li>
      </ul>
     </span>
     <button type="button" class="language" disabled :title="t('Chưa hỗ trợ: backend chưa có API xóa đại lý.','Not supported: the backend has no reseller delete API.')">{{t('Gỡ bỏ','Remove')}}</button>
     <button type="button" class="language" :disabled="busy" @click="assignAccess(detail.reseller)">{{t('Cấp quyền khách hàng','Assign customer access')}}</button>
     <button type="button" class="language" :disabled="busy" @click="convert([detail.reseller])">{{t('Chuyển đổi sang Khách hàng','Convert to customer')}}</button>
    </div>
    <div v-if="tab==='domains'" class="table-wrap"><table v-if="detail.domains.length"><thead><tr><th>{{t('Tên miền','Domain')}}</th><th>{{t('Loại','Kind')}}</th><th>{{t('Khách hàng','Customer')}}</th></tr></thead>
     <tbody><tr v-for="d in detail.domains" :key="d.hostname"><td>{{d.hostname}}</td><td>{{d.kind}}</td><td>{{d.customerName}}</td></tr></tbody></table>
     <p v-else>{{t('Không có mục nào.','No items.')}}</p></div>
    <div v-else-if="tab==='subscriptions'" class="table-wrap"><table v-if="detail.subscriptions.length"><thead><tr><th>{{t('Thuê bao','Subscription')}}</th><th>{{t('Khách hàng','Customer')}}</th><th>{{t('Trạng thái','Status')}}</th><th>{{t('Hết hạn','Ends')}}</th></tr></thead>
     <tbody><tr v-for="s in detail.subscriptions" :key="s.tenantId+':'+s.displayName"><td>{{s.displayName}}</td><td>{{s.customerName}}</td><td>{{s.status}}</td><td>{{date(s.endsUtc)}}</td></tr></tbody></table>
     <p v-else>{{t('Không có mục nào.','No items.')}}</p></div>
    <div v-else class="table-wrap"><table v-if="detail.customers.length"><thead><tr><th>{{t('Khách hàng','Customer')}}</th><th>{{t('Mã khách hàng','Customer ID')}}</th><th>{{t('Thuê bao','Subscriptions')}}</th><th>{{t('Website','Websites')}}</th><th>{{t('Ngày tạo','Created')}}</th></tr></thead>
     <tbody><tr v-for="c in detail.customers" :key="c.tenantId"><td>{{c.displayName}}</td><td>{{c.tenantId}}</td><td>{{c.subscriptionCount}}</td><td>{{c.websiteCount}}</td><td>{{date(c.createdUtc)}}</td></tr></tbody></table>
     <p v-else>{{t('Không có mục nào.','No items.')}}</p></div>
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
     <dl><dt>{{t('Khách hàng của đại lý','Reseller customers')}}</dt><dd>{{detail.reseller.customerCount}}</dd>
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
</section>`
};
