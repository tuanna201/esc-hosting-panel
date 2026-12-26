import { computed, ref, watch } from 'vue';
import { PAGE_SIZES, actionableIds, filterAccounts, pageAccounts, sortAccounts } from './accountList.js';

// Plesk-style table for the admin "Advanced account administration" list.
// It only renders and emits; the parent owns every request, confirmation and the temp-password dialog.
export default {
 props: ['accounts', 'roles', 'selfId', 'busy', 'lang'],
 emits: ['change-role', 'toggle', 'temp-password', 'bulk-enabled'],
 setup(props, { emit }) {
  const vi = () => props.lang === 'vi';
  const t = (a, b) => vi() ? a : b;
  const query = ref(''), role = ref(''), status = ref('');
  const sortBy = ref('username'), desc = ref(false), pageNo = ref(1), pageSize = ref(25);
  const selected = ref([]), editing = ref(''), editRole = ref(''), menu = ref('');
  const filtered = computed(() => sortAccounts(filterAccounts(props.accounts, { query: query.value, role: role.value, status: status.value }), sortBy.value, desc.value));
  const view = computed(() => pageAccounts(filtered.value, pageNo.value, pageSize.value));
  const selectable = computed(() => new Set(actionableIds(props.accounts, props.selfId)));
  const pageIds = computed(() => view.value.rows.filter(a => selectable.value.has(a.accountId)).map(a => a.accountId));
  const allSelected = computed(() => pageIds.value.length > 0 && pageIds.value.every(id => selected.value.includes(id)));
  watch([query, role, status, pageSize], () => { pageNo.value = 1; });
  watch(() => props.accounts, rows => { const ids = new Set((rows ?? []).map(a => a.accountId)); selected.value = selected.value.filter(id => ids.has(id)); editing.value = ''; menu.value = ''; });
  const sort = column => { if (sortBy.value === column) desc.value = !desc.value; else { sortBy.value = column; desc.value = false; } };
  const arrow = column => sortBy.value === column ? (desc.value ? ' ↓' : ' ↑') : '';
  const toggleAll = () => { selected.value = allSelected.value ? selected.value.filter(id => !pageIds.value.includes(id)) : [...new Set([...selected.value, ...pageIds.value])]; };
  const startEdit = a => { editing.value = a.accountId; editRole.value = a.role; menu.value = ''; };
  const applyEdit = a => { emit('change-role', { account: a, role: editRole.value }); };
  const bulk = enabled => { const ids = selected.value.filter(id => selectable.value.has(id)); if (ids.length) emit('bulk-enabled', { ids, enabled }); };
  const fmt = value => { const d = new Date(value); return Number.isNaN(d.getTime()) ? '—' : d.toLocaleDateString(vi() ? 'vi-VN' : 'en-US'); };
  const roleText = r => r;
  return { query, role, status, sortBy, pageNo, pageSize, selected, editing, editRole, menu, filtered, view, selectable, allSelected, sort, arrow, toggleAll, startEdit, applyEdit, bulk, fmt, roleText, t, PAGE_SIZES };
 },
 template: `<div class="accounts-plesk" data-role="accounts-table">
  <div class="plesk-toolbar">
   <button type="button" class="linklike" data-action="bulk-disable" :disabled="busy||!selected.length" @click="bulk(false)">{{t('Khóa','Disable')}}</button>
   <button type="button" class="linklike" data-action="bulk-enable" :disabled="busy||!selected.length" @click="bulk(true)">{{t('Mở khóa','Enable')}}</button>
   <span class="plesk-selected" v-if="selected.length">{{t('Đã chọn','Selected')}}: {{selected.length}}</span>
   <input type="search" v-model="query" class="plesk-search" :placeholder="t('Tìm theo tên, email, tên đăng nhập','Search by name, e-mail or username')" :aria-label="t('Tìm kiếm','Search')">
   <select v-model="role" :aria-label="t('Lọc vai trò','Filter by role')"><option value="">{{t('Mọi vai trò','All roles')}}</option><option v-for="r in roles" :key="r" :value="r">{{r}}</option></select>
   <select v-model="status" :aria-label="t('Lọc trạng thái','Filter by status')"><option value="">{{t('Mọi trạng thái','Any status')}}</option><option value="active">{{t('Hoạt động','Active')}}</option><option value="disabled">{{t('Đã khóa','Disabled')}}</option></select>
  </div>
  <div class="plesk-listbar"><span>{{t('Tổng cộng','Total')}} {{filtered.length}} {{t('mục','items')}}</span><span v-if="view.pages>1">{{t('Trang','Page')}}: <button v-for="n in view.pages" :key="n" type="button" class="linklike" :aria-current="n===view.page?'page':null" @click="pageNo=n">{{n}}</button></span><span>{{t('Các mục trên mỗi trang','Items per page')}}: <button v-for="n in PAGE_SIZES" :key="n" type="button" class="linklike" :aria-current="n===pageSize?'true':null" @click="pageSize=n">{{n===0?t('Tất cả','All'):n}}</button></span></div>
  <div v-if="view.rows.length" class="table-wrap customer-table account-table"><table><thead><tr>
   <th class="chk"><input type="checkbox" :checked="allSelected" @change="toggleAll" :aria-label="t('Chọn tất cả','Select all')"></th>
   <th><button type="button" class="linklike" @click="sort('username')">{{t('Tên đăng nhập','Username')}}{{arrow('username')}}</button></th>
   <th><button type="button" class="linklike" @click="sort('name')">{{t('Tên liên hệ','Contact name')}}{{arrow('name')}}</button></th>
   <th><button type="button" class="linklike" @click="sort('email')">Email{{arrow('email')}}</button></th>
   <th><button type="button" class="linklike" @click="sort('role')">{{t('Vai trò','Role')}}{{arrow('role')}}</button></th>
   <th><button type="button" class="linklike" @click="sort('status')">{{t('Trạng thái','Status')}}{{arrow('status')}}</button></th>
   <th><button type="button" class="linklike" @click="sort('created')">{{t('Ngày tạo','Created')}}{{arrow('created')}}</button></th>
   <th></th></tr></thead><tbody>
   <tr v-for="a in view.rows" :key="a.accountId" :data-account="a.username">
    <td class="chk"><input type="checkbox" v-model="selected" :value="a.accountId" :disabled="!selectable.has(a.accountId)" :aria-label="a.username"></td>
    <td><span class="plesk-state" :class="a.enabled?'on':'off'" role="img" :aria-label="a.enabled?t('Hoạt động','Active'):t('Đã khóa','Disabled')">{{a.enabled?'✔':'‖'}}</span> <strong>{{a.username}}</strong><small v-if="!selectable.has(a.accountId)"> ({{t('bạn','you')}})</small></td>
    <td>{{a.contactName||'—'}}</td>
    <td>{{a.email||'—'}}</td>
    <td><template v-if="editing===a.accountId"><select v-model="editRole" :aria-label="t('Vai trò','Role')"><option v-for="r in roles" :key="r" :value="r">{{r}}</option></select> <button type="button" class="linklike" data-action="apply-role" :disabled="busy||editRole===a.role" @click="applyEdit(a)">{{t('Áp dụng','Apply')}}</button><button type="button" class="linklike" @click="editing=''">{{t('Hủy','Cancel')}}</button></template><template v-else>{{roleText(a.role)}}</template></td>
    <td>{{a.enabled?t('Hoạt động','Active'):t('Đã khóa','Disabled')}}</td>
    <td>{{fmt(a.createdUtc)}}</td>
    <td class="row-actions"><details v-if="selectable.has(a.accountId)" :open="menu===a.accountId" @toggle="menu=$event.target.open?a.accountId:(menu===a.accountId?'':menu)"><summary>{{t('Hành động','Actions')}}</summary><div class="row-menu">
     <button type="button" class="linklike" data-action="change-role" :disabled="busy" @click="startEdit(a)">{{t('Đổi vai trò','Change role')}}</button>
     <button type="button" class="linklike" data-action="toggle-enabled" :disabled="busy" @click="menu='';$emit('toggle',a)">{{a.enabled?t('Khóa','Disable'):t('Mở khóa','Enable')}}</button>
     <button type="button" class="linklike" data-action="temp-password" :disabled="busy" @click="menu='';$emit('temp-password',a)">{{t('Mật khẩu tạm / email','Temp password / email')}}</button>
    </div></details></td>
   </tr></tbody></table></div>
  <p v-else class="notice">{{t('Không có tài khoản phù hợp.','No matching accounts.')}}</p>
 </div>`
};
