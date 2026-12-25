import { computed, onMounted, onUnmounted, ref, watch } from 'vue';
import { explain } from './feedback.js';

// "Gói dịch vụ đại lý": admin-only list and editor of reseller plans. A null limit is unlimited.
// Hosting plans (ServicePlans.js) size one subscription; a reseller plan caps a whole reseller account.
export const limitFields = [
 ['maxCustomers', 'Khách hàng', 'Customers', 1, 1000000, 10],
 ['maxSubscriptions', 'Thuê bao', 'Subscriptions', 1, 1000000, 20],
 ['maxWebsites', 'Website', 'Websites', 1, 1000000, 20],
 ['maxDomains', 'Tên miền', 'Domains', 1, 1000000, 50],
 ['maxDatabases', 'Cơ sở dữ liệu', 'Databases', 0, 1000000, 20],
 ['maxTransferAccounts', 'Tài khoản FTP/SFTP', 'FTP/SFTP accounts', 0, 1000000, 20],
 ['diskQuotaMb', 'Dung lượng đĩa (MB)', 'Disk (MB)', 1, 1000000000000, 102400],
 ['bandwidthQuotaMbMonth', 'Lưu lượng (MB/tháng)', 'Traffic (MB/month)', 1, 1000000000000, 1024000]
];
export const permissionFields = [
 ['createWebsites', 'Tạo website cho khách hàng', 'Create websites for customers'],
 ['manageDomains', 'Thêm tên miền phụ và bí danh', 'Add domain aliases and subdomains'],
 ['manageDatabases', 'Tạo cơ sở dữ liệu', 'Create databases'],
 ['manageFtp', 'Tạo tài khoản FTP/SFTP', 'Create FTP/SFTP accounts']
];

export function draftOf(source = {}, copy = false) {
 const limits = {};
 for (const [key] of limitFields) limits[key] = source.limits ? source.limits[key] ?? null : null;
 return {
  planCode: copy ? '' : source.planCode ?? '', displayName: copy ? '' : source.displayName ?? '', enabled: copy || (source.enabled ?? true), limits,
  overusePolicy: source.overusePolicy ?? 'block',
  permissions: { createWebsites: true, manageDomains: true, manageDatabases: true, manageFtp: true, ...(source.permissions ?? {}) }
 };
}

// First invalid limit, or undefined. Unlimited (null) is always valid.
export function invalidLimit(draft) {
 return limitFields.find(([key, , , min, max]) => {
  const value = draft.limits[key];
  return value !== null && (!Number.isInteger(value) || value < min || value > max);
 });
}

export function bodyOf(draft) {
 return { planCode: draft.planCode.trim(), displayName: draft.displayName.trim(), enabled: draft.enabled, limits: { ...draft.limits }, overusePolicy: draft.overusePolicy, permissions: { ...draft.permissions } };
}

export const amount = n => n === null || n === undefined ? null : n % 1024 === 0 && n >= 1024 ? n / 1024 + ' GB' : n + ' MB';

export default {
 props: ['token', 'lang'],
 setup(props) {
  const t = (vi, en) => props.lang === 'vi' ? vi : en;
  const plans = ref([]), busy = ref(false), error = ref(''), message = ref('');
  const search = ref(''), selected = ref([]), draft = ref(null), original = ref(null), tab = ref(0), confirmRemove = ref(false);
  const scope = new AbortController();
  onUnmounted(() => scope.abort());
  async function call(path, method = 'GET', body) {
   const response = await fetch('/api/v1/admin/reseller-plans' + path, {
    method, signal: scope.signal, cache: 'no-store',
    headers: { Authorization: 'Bearer ' + props.token, 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body)
   });
   if (!response.ok) throw Object.assign(Error('HTTP ' + response.status), { status: response.status });
   return response.status === 204 ? null : response.json();
  }
  async function run(work) {
   if (busy.value) return false;
   busy.value = true; error.value = '';
   try { await work(); return true; }
   catch (e) { if (!scope.signal.aborted) error.value = explain(e, props.lang); return false; }
   finally { if (!scope.signal.aborted) busy.value = false; }
  }
  const load = () => run(async () => {
   plans.value = await call('');
   selected.value = selected.value.filter(id => plans.value.some(p => p.planId === id));
  });
  onMounted(load);
  const rows = computed(() => plans.value.filter(p => (p.displayName + ' ' + p.planCode).toLowerCase().includes(search.value.trim().toLowerCase())));
  const chosen = computed(() => plans.value.filter(p => selected.value.includes(p.planId)));
  const canCopy = computed(() => chosen.value.length === 1);
  const canRemove = computed(() => chosen.value.length > 0 && chosen.value.every(p => !p.resellerCount));
  const allChosen = computed(() => rows.value.length > 0 && rows.value.every(p => selected.value.includes(p.planId)));
  const chooseAll = on => { selected.value = on ? [...new Set([...selected.value, ...rows.value.map(p => p.planId)])] : selected.value.filter(id => !rows.value.some(p => p.planId === id)); };
  watch(selected, () => { confirmRemove.value = false; });

  function open(plan = {}, copy = false) {
   error.value = ''; message.value = ''; tab.value = 0;
   original.value = copy ? null : plan.planId ? plan : null;
   draft.value = draftOf(plan, copy);
  }
  const copySelected = () => { if (canCopy.value) open(chosen.value[0], true); };
  const invalid = computed(() => draft.value ? invalidLimit(draft.value) : undefined);
  function setUnlimited(key, on) {
   const field = limitFields.find(f => f[0] === key);
   draft.value.limits[key] = on ? null : field[5];
  }
  async function save() {
   if (busy.value || !draft.value) return false;
   if (invalid.value) { tab.value = 0; return false; }
   const data = bodyOf(draft.value);
   if (!data.displayName || !/^[A-Za-z0-9._-]{1,64}$/.test(data.planCode)) return false;
   const id = original.value?.planId;
   const ok = await run(async () => { await call(id ? '/' + encodeURIComponent(id) : '', id ? 'PUT' : 'POST', data); plans.value = await call(''); });
   if (ok) { draft.value = null; original.value = null; selected.value = []; message.value = t('Đã lưu gói ', 'Saved plan ') + data.planCode; }
   return ok;
  }
  async function remove() {
   if (!canRemove.value || busy.value) return false;
   if (!confirmRemove.value) { confirmRemove.value = true; return false; }
   const ids = chosen.value.map(p => p.planId);
   const ok = await run(async () => { for (const id of ids) await call('/' + encodeURIComponent(id), 'DELETE'); });
   confirmRemove.value = false;
   await load();
   if (ok) { selected.value = []; message.value = t('Đã gỡ bỏ gói đã chọn.', 'Removed the selected plans.'); }
   return ok;
  }
  const limitText = (value, unit) => value === null || value === undefined ? t('Không giới hạn', 'Unlimited') : unit ? amount(value) : String(value);
  const policyText = policy => policy === 'notify' ? t('Cho phép vượt, chỉ thông báo', 'Overuse allowed, notify only') : t('Không cho phép vượt', 'Overuse not allowed');
  return { t, plans, busy, error, message, search, selected, rows, chosen, canCopy, canRemove, allChosen, chooseAll, draft, original, tab, confirmRemove, open, copySelected, invalid, setUnlimited, save, remove, load,
   limitFields, permissionFields, limitText, policyText, amount };
 },
 template: `<div class="reseller-plans">
 <p v-if="error" role="alert">{{error}}</p>
 <template v-if="!draft">
  <p>{{t('Gói dịch vụ đại lý đặt giới hạn tài nguyên và quyền cho cả tài khoản đại lý: số khách hàng, thuê bao, website, tên miền, CSDL, FTP, dung lượng và lưu lượng.','Reseller plans cap and permit a whole reseller account: customers, subscriptions, websites, domains, databases, FTP, disk and traffic.')}}</p>
  <p role="status" v-if="message">{{message}}</p>
  <div class="plesk-toolbar">
   <button type="button" data-action="add" :disabled="busy" @click="open()">＋ {{t('Thêm gói dịch vụ','Add plan')}}</button>
   <button type="button" data-action="copy" :disabled="busy||!canCopy" :title="canCopy?'':t('Chọn đúng một gói để sao chép.','Select exactly one plan to copy.')" @click="copySelected">{{t('Các gói bản sao','Copy plans')}}</button>
   <button type="button" data-action="remove" :disabled="busy||!canRemove" :title="canRemove?'':t('Chọn gói chưa gán cho đại lý nào để gỡ bỏ.','Select plans that no reseller uses to remove them.')" @click="remove">{{confirmRemove?t('Bấm lần nữa để gỡ bỏ','Click again to remove'):t('Gỡ bỏ','Remove')}}</button>
   <button type="button" class="plan-light" :disabled="busy" @click="load">{{t('Tải lại','Refresh')}}</button>
   <span class="plesk-search"><input type="search" v-model="search" :placeholder="t('Tìm tên hoặc mã gói','Search by name or code')" :aria-label="t('Tìm gói','Search plans')"></span>
  </div>
  <div class="plesk-listbar"><span class="plesk-total">{{t('Tổng số','Total')}}: {{rows.length}}</span></div>
  <div class="table-wrap"><table data-table="reseller-plans"><thead><tr>
   <th><input type="checkbox" :checked="allChosen" :disabled="!rows.length" :aria-label="t('Chọn tất cả','Select all')" @change="chooseAll($event.target.checked)"></th>
   <th>{{t('Tên gói dịch vụ','Plan name')}}</th><th>{{t('Khách hàng','Customers')}}</th><th>{{t('Thuê bao','Subscriptions')}}</th><th>{{t('Website','Websites')}}</th>
   <th>{{t('Dung lượng đĩa','Disk space')}}</th><th>{{t('Lưu lượng','Traffic')}}</th><th>{{t('Số lượng đại lý','Resellers')}}</th><th>{{t('Trạng thái','Status')}}</th>
  </tr></thead><tbody><tr v-for="p in rows" :key="p.planId">
   <td><input type="checkbox" v-model="selected" :value="p.planId" :aria-label="t('Chọn ','Select ')+p.displayName"></td>
   <td><button type="button" class="plan-link" :disabled="busy" @click="open(p)">{{p.displayName}}</button><small> {{p.planCode}}</small></td>
   <td>{{limitText(p.limits.maxCustomers)}}</td><td>{{limitText(p.limits.maxSubscriptions)}}</td><td>{{limitText(p.limits.maxWebsites)}}</td>
   <td>{{limitText(p.limits.diskQuotaMb,true)}}</td><td>{{limitText(p.limits.bandwidthQuotaMbMonth,true)}}<span v-if="p.limits.bandwidthQuotaMbMonth!==null">/{{t('tháng','month')}}</span></td>
   <td>{{p.resellerCount}}</td><td>{{p.enabled?t('Đang cấp','Enabled'):t('Ngừng cấp','Disabled')}}</td>
  </tr><tr v-if="!rows.length"><td colspan="9">{{busy?t('Đang tải…','Loading…'):t('Chưa có gói dịch vụ đại lý.','No reseller plans yet.')}}</td></tr></tbody></table></div>
 </template>
 <form v-else @submit.prevent="save" data-form="reseller-plan">
  <h3>{{original?.displayName||t('Thêm gói dịch vụ đại lý','Add reseller plan')}}</h3>
  <p v-if="original?.resellerCount" class="notice">{{t('Thay đổi hạn mức áp dụng ngay cho các đại lý đang dùng gói. Số đại lý','Limit changes apply at once to resellers on this plan. Resellers')}} · {{original.resellerCount}}</p>
  <div class="fields"><label>{{t('Tên gói','Plan name')}}<input required pattern=".*[^ ].*" maxlength="128" v-model="draft.displayName"></label>
   <label>{{t('Mã gói','Plan code')}}<input required maxlength="64" pattern="[a-zA-Z0-9._\\-]+" v-model="draft.planCode" placeholder="R100"></label></div>
  <div class="plan-bar plan-tabs"><button v-for="(name,i) in [t('Tài nguyên','Resources'),t('Quyền hạn','Permissions'),t('Vượt hạn mức','Overuse')]" :key="i" type="button" :aria-pressed="tab===i" @click="tab=i">{{name}}</button></div>
  <div v-if="tab===0" class="fields">
   <div v-for="f in limitFields" :key="f[0]" :data-limit="f[0]">
    <label>{{t(f[1],f[2])}}<input type="number" :min="f[3]" :max="f[4]" :disabled="draft.limits[f[0]]===null" :value="draft.limits[f[0]]" @input="draft.limits[f[0]]=$event.target.value===''?NaN:Number($event.target.value)"></label>
    <label class="inline"><input type="checkbox" :checked="draft.limits[f[0]]===null" @change="setUnlimited(f[0],$event.target.checked)"> {{t('Không giới hạn','Unlimited')}}</label>
   </div>
   <p class="notice" role="note">{{t('Tài khoản thư: chưa có dữ liệu thư trong hệ thống nên chưa có hạn mức này.','Mail accounts: the panel has no mail data yet, so there is no limit for them.')}}</p>
  </div>
  <div v-else-if="tab===1" class="plan-bar" data-tab="permissions"><label v-for="f in permissionFields" :key="f[0]"><input type="checkbox" v-model="draft.permissions[f[0]]"> {{t(f[1],f[2])}}</label>
   <p class="notice" role="note">{{t('Quyền chỉ áp dụng khi chính tài khoản đại lý thao tác; quản trị viên không bị giới hạn.','Permissions apply only when the reseller signs in itself; administrators are not restricted.')}}</p></div>
  <div v-else class="plan-bar" data-tab="overuse">
   <label><input type="radio" value="block" v-model="draft.overusePolicy"> {{policyText('block')}}</label>
   <label><input type="radio" value="notify" v-model="draft.overusePolicy"> {{policyText('notify')}}</label>
   <p class="notice" role="note">{{t('Khi không cho phép vượt, khách hàng, thuê bao, website, tên miền, CSDL và FTP mới bị từ chối khi chạm hạn mức hoặc khi dung lượng/lưu lượng đo được đã vượt. Khi chỉ thông báo, thao tác vẫn thành công và mức vượt hiển thị ở trang đại lý.','When overuse is not allowed, new customers, subscriptions, websites, domains, databases and FTP accounts are refused at the limit or when measured disk/traffic is over. When notify only, actions succeed and the overuse shows on the reseller page.')}}</p></div>
  <p v-if="invalid" role="alert">{{t(invalid[1],invalid[2])}} · {{invalid[3]}}–{{invalid[4]}}</p>
  <label v-if="original"><input type="checkbox" v-model="draft.enabled" :disabled="!!original.resellerCount"> {{t('Cho phép cấp gói','Enable plan')}}</label>
  <div class="plan-bar"><button :disabled="busy||!draft.displayName.trim()||!!invalid">{{t('Lưu gói','Save plan')}}</button>
   <button type="button" class="plan-light" :disabled="busy" @click="draft=null;error=''">{{t('Hủy','Cancel')}}</button></div>
 </form></div>`
};
