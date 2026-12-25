import { onMounted, onUnmounted, ref } from 'vue';
import { explain } from './feedback.js';

// "Các dịch vụ bổ sung": admin catalog of add-ons and their assignment to subscriptions.
// The server only turns this on with ESC_PANEL_ADDONS=1; GET /api/v1/admin/addons then answers enabled:true.
export const limitFields = [
 ['extraWebsites', 'Website thêm', 'Extra websites', 1000],
 ['extraDomainsPerSite', 'Tên miền thêm / website', 'Extra domains / site', 1000],
 ['extraDatabasesPerSite', 'CSDL thêm / website', 'Extra databases / site', 1000],
 ['extraBackupSetsPerSite', 'Bản sao lưu thêm / website', 'Extra backups / site', 1000],
 ['extraScheduledTasksPerSite', 'Tác vụ định kỳ thêm / website', 'Extra scheduled tasks / site', 1000],
 ['extraTransferAccountsPerSite', 'FTP/SFTP thêm / website', 'Extra FTP/SFTP / site', 1000],
 ['extraDiskMb', 'Dung lượng đĩa thêm (MB)', 'Extra disk (MB)', 10485760],
 ['extraBandwidthMbMonth', 'Lưu lượng thêm (MB/tháng)', 'Extra traffic (MB/month)', 10485760],
 ['extraDatabaseMb', 'Dung lượng CSDL thêm (MB)', 'Extra database (MB)', 10485760]
];
export const grantFields = [['grantPhp', 'Cấp PHP', 'Grant PHP'], ['grantAspnet', 'Cấp ASP.NET', 'Grant ASP.NET'], ['grantSsl', 'Cấp SSL', 'Grant SSL']];

export function draftOf(source = {}) {
 const draft = { addonCode: source.addonCode ?? '', displayName: source.displayName ?? '', enabled: source.enabled ?? true };
 for (const [key] of limitFields) draft[key] = source.limits?.[key] ?? 0;
 for (const [key] of grantFields) draft[key] = source.limits?.[key] ?? false;
 return draft;
}
// An add-on must add something, and every number must be a whole number within range.
export function invalidDraft(draft) {
 if (!/^[A-Za-z0-9._-]{1,64}$/.test(draft.addonCode) || !draft.displayName.trim() || draft.displayName.length > 128) return 'name';
 for (const [key, , , max] of limitFields) if (!Number.isInteger(draft[key]) || draft[key] < 0 || draft[key] > max) return key;
 if (limitFields.every(([key]) => draft[key] === 0) && grantFields.every(([key]) => !draft[key])) return 'empty';
 return '';
}

export default {
 props: ['token', 'lang'],
 setup(props) {
  const t = (vi, en) => props.lang === 'vi' ? vi : en;
  const supported = ref(null), items = ref([]), busy = ref(false), error = ref(''), message = ref('');
  const draft = ref(null), editing = ref(null);
  const find = ref(''), found = ref([]), target = ref(null), assigned = ref([]);
  const scope = new AbortController();
  onUnmounted(() => scope.abort());
  async function call(path, method = 'GET', body) {
   const response = await fetch('/api/v1/admin/' + path, {
    method, signal: scope.signal, cache: 'no-store',
    headers: { Authorization: 'Bearer ' + props.token, 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body)
   });
   if (!response.ok) throw Object.assign(Error('HTTP ' + response.status), { status: response.status });
   return response.status === 204 ? null : response.json();
  }
  async function load() {
   busy.value = true; error.value = '';
   try { const data = await call('addons'); supported.value = data.enabled; items.value = data.items ?? []; }
   catch (e) { if (e.name !== 'AbortError') error.value = explain(e, props.lang); }
   finally { busy.value = false; }
  }
  onMounted(load);
  function open(item) { editing.value = item ?? null; draft.value = draftOf(item ?? {}); error.value = ''; message.value = ''; }
  async function save() {
   if (busy.value || invalidDraft(draft.value)) return;
   busy.value = true; error.value = '';
   try {
    const d = draft.value;
    await call(editing.value ? 'addons/' + editing.value.addonId : 'addons', editing.value ? 'PUT' : 'POST', { ...d, displayName: d.displayName.trim() });
    message.value = t('Đã lưu dịch vụ bổ sung ', 'Saved add-on ') + d.addonCode; draft.value = null; await load();
   } catch (e) { if (e.name !== 'AbortError') error.value = e.status === 409 ? t('Mã dịch vụ đã tồn tại.', 'That add-on code already exists.') : explain(e, props.lang); }
   finally { busy.value = false; }
  }
  async function toggle(item) {
   if (busy.value) return;
   busy.value = true; error.value = '';
   try { await call('addons/' + item.addonId, 'PUT', { addonCode: item.addonCode, displayName: item.displayName, enabled: !item.enabled, ...item.limits }); await load(); }
   catch (e) { if (e.name !== 'AbortError') error.value = explain(e, props.lang); }
   finally { busy.value = false; }
  }
  async function search() {
   error.value = '';
   try { const data = await call('subscriptions?name=' + encodeURIComponent(find.value.trim()) + '&size=10'); found.value = data.items ?? []; }
   catch (e) { if (e.name !== 'AbortError') error.value = explain(e, props.lang); }
  }
  async function choose(row) {
   target.value = row; error.value = '';
   try { assigned.value = (await call('subscriptions/' + row.subscriptionId + '/addons')).map(a => ({ addonId: a.addonId, quantity: a.quantity })); }
   catch (e) { if (e.name !== 'AbortError') error.value = explain(e, props.lang); }
  }
  const quantityOf = id => assigned.value.find(a => a.addonId === id)?.quantity ?? 0;
  function setQuantity(id, value) {
   const n = Math.max(0, Math.min(20, Number.parseInt(value, 10) || 0));
   assigned.value = assigned.value.filter(a => a.addonId !== id);
   if (n > 0) assigned.value.push({ addonId: id, quantity: n });
  }
  async function saveAssignment() {
   if (busy.value || !target.value) return;
   busy.value = true; error.value = '';
   try { await call('subscriptions/' + target.value.subscriptionId + '/addons', 'PUT', { items: assigned.value }); message.value = t('Đã cập nhật dịch vụ bổ sung của thuê bao.', 'Subscription add-ons updated.'); await load(); }
   catch (e) { if (e.name !== 'AbortError') error.value = e.status === 409 ? t('Không thể gán dịch vụ đang tắt.', 'A disabled add-on cannot be newly assigned.') : explain(e, props.lang); }
   finally { busy.value = false; }
  }
  return { t, supported, items, busy, error, message, draft, editing, open, save, toggle, find, found, search, target, choose, quantityOf, setQuantity, saveAssignment, limitFields, grantFields, invalid: () => draft.value ? invalidDraft(draft.value) : '' };
 },
 template: `<div class="addons-page">
 <p v-if="error" role="alert">{{error}}</p>
 <p role="status" v-if="message">{{message}}</p>
 <template v-if="supported===null"><p>{{t('Đang tải…','Loading…')}}</p></template>
 <template v-else-if="!supported">
  <p>{{t('Dịch vụ bổ sung mở rộng gói dịch vụ lưu trữ bằng tài nguyên hoặc tính năng phụ.','Additional services extend hosting plans with extra resources or features.')}}</p>
  <p class="notice" role="note" data-role="addons-off">{{t('Máy chủ chưa hỗ trợ dịch vụ bổ sung nên các thao tác bên dưới tạm khóa.','The server does not support additional services yet, so the actions below are disabled.')}}</p>
 </template>
 <template v-else-if="draft">
  <form @submit.prevent="save">
   <h3>{{editing?editing.displayName:t('Thêm dịch vụ bổ sung','Add additional service')}}</h3>
   <div class="fields"><label>{{t('Tên dịch vụ','Service name')}}<input required maxlength="128" v-model="draft.displayName"></label>
    <label>{{t('Mã dịch vụ','Service code')}}<input required maxlength="64" pattern="[a-zA-Z0-9._\\\\-]+" v-model="draft.addonCode"></label></div>
   <div class="fields"><label v-for="f in limitFields" :key="f[0]">{{t(f[1],f[2])}}<input type="number" min="0" :max="f[3]" v-model.number="draft[f[0]]"></label></div>
   <div class="plan-bar"><label v-for="g in grantFields" :key="g[0]"><input type="checkbox" v-model="draft[g[0]]"> {{t(g[1],g[2])}}</label></div>
   <p v-if="invalid()==='empty'" role="alert">{{t('Dịch vụ phải thêm ít nhất một hạn mức hoặc quyền.','An add-on must add at least one limit or permission.')}}</p>
   <div class="plan-bar"><button :disabled="busy||!!invalid()">{{t('Lưu','Save')}}</button><button type="button" class="plan-light" :disabled="busy" @click="draft=null">{{t('Hủy','Cancel')}}</button></div>
  </form>
 </template>
 <template v-else>
  <p>{{t('Hạn mức hiệu lực của thuê bao = hạn mức của gói + (phần bổ sung × số lượng). Quyền PHP/ASP.NET/SSL được cộng thêm, không bao giờ bị rút bớt.','A subscription\\'s effective limit = plan limit + (add-on extra × quantity). PHP/ASP.NET/SSL permissions are only ever added.')}}</p>
  <div class="plesk-toolbar"><button type="button" :disabled="busy" @click="open()">＋ {{t('Thêm dịch vụ','Add service')}}</button></div>
  <ul class="plain-list" data-role="addon-list"><li v-for="a in items" :key="a.addonId">
   <strong>{{a.displayName}}</strong> <code>{{a.addonCode}}</code> · {{a.enabled?t('Đang cấp','Enabled'):t('Ngừng cấp','Disabled')}} · {{t('Thuê bao','Subscriptions')}}: {{a.subscriptions}}
   <button type="button" class="plan-light" :disabled="busy" @click="open(a)">{{t('Sửa','Edit')}}</button>
   <button type="button" class="plan-light" :disabled="busy" @click="toggle(a)">{{a.enabled?t('Ngừng cấp','Disable'):t('Cho phép cấp','Enable')}}</button>
  </li><li v-if="!items.length">{{t('Chưa có dịch vụ bổ sung.','No additional services yet.')}}</li></ul>
  <h3>{{t('Gán cho thuê bao','Assign to a subscription')}}</h3>
  <form class="plesk-search" @submit.prevent="search"><input type="search" v-model="find" :placeholder="t('Tìm thuê bao theo tên','Search subscriptions by name')" :aria-label="t('Tìm thuê bao','Search subscriptions')"><button :disabled="busy">{{t('Tìm','Search')}}</button></form>
  <ul class="plain-list"><li v-for="r in found" :key="r.subscriptionId"><button type="button" class="plan-link" @click="choose(r)">{{r.displayName}}</button> · {{r.customerName}} · {{r.planName}}</li></ul>
  <div v-if="target"><h4>{{target.displayName}}</h4>
   <label v-for="a in items" :key="a.addonId" style="display:block">{{a.displayName}} <input type="number" min="0" max="20" :value="quantityOf(a.addonId)" @input="setQuantity(a.addonId,$event.target.value)" :aria-label="a.displayName"></label>
   <button type="button" :disabled="busy" @click="saveAssignment">{{t('Lưu phần bổ sung của thuê bao','Save subscription add-ons')}}</button></div>
 </template>
 </div>`
};
