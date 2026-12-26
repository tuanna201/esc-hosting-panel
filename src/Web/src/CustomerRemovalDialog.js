import { computed, onMounted, onUnmounted, ref } from 'vue';
import { canCancel, customerRemovalError, customerRemovalReady, removalProgress } from './customerRemoval.js';

// Admin-only "remove customer" panel for ONE selected customer. The server decides whether the feature is on
// (ESC_PANEL_CUSTOMER_REMOVAL); with it off the button stays disabled and the panel says so.
export default {
 props: ['token', 'lang', 'accountId', 'username', 'label'],
 emits: ['changed', 'close'],
 setup(props, { emit }) {
  const vi = () => props.lang === 'vi';
  const t = (a, b) => vi() ? a : b;
  const info = ref(null), typed = ref(''), code = ref(''), busy = ref(false), error = ref('');
  const controller = new AbortController();
  let timer = 0;
  onUnmounted(() => { controller.abort(); clearInterval(timer); });
  const base = () => '/api/v1/admin/customers/' + encodeURIComponent(props.accountId) + '/removal';
  async function call(url, method) {
   const r = await fetch(url, { method, headers: { Authorization: 'Bearer ' + props.token, 'Content-Type': 'application/json' }, cache: 'no-store', signal: controller.signal,
    body: method === 'POST' && url === base() ? JSON.stringify({ confirm: true, confirmUsername: typed.value, totpCode: code.value.trim() || null }) : undefined });
   if (!r.ok) { const body = await r.json().catch(() => ({})); throw Object.assign(new Error('HTTP ' + r.status), { status: r.status, code: body.code }); }
   return r.json().catch(() => null);
  }
  async function load() {
   try { info.value = await call(base(), 'GET'); error.value = ''; }
   catch (e) { if (e?.name !== 'AbortError') error.value = customerRemovalError(e.status ?? 0, e.code, vi()); }
  }
  async function run(action) {
   if (busy.value) return;
   busy.value = true; error.value = '';
   try { await action(); code.value = ''; await load(); emit('changed'); }
   catch (e) { if (e?.name !== 'AbortError') error.value = customerRemovalError(e.status ?? 0, e.code, vi()); }
   finally { busy.value = false; }
  }
  const remove = () => run(() => call(base(), 'POST'));
  const cancel = () => run(() => call(base() + '/cancel', 'POST'));
  onMounted(() => { load(); timer = setInterval(() => { if (info.value?.status && !['completed', 'cancelled', 'needsAttention'].includes(info.value.status.state)) load(); }, 15000); });
  const ready = computed(() => customerRemovalReady({ username: props.username, info: info.value, typed: typed.value, code: code.value }));
  const progress = computed(() => removalProgress(info.value?.status, vi()));
  const preview = computed(() => info.value?.preview);
  const active = computed(() => info.value?.status && !['completed', 'cancelled'].includes(info.value.status.state));
  const modeText = mode => mode === 'remove' ? t('Gỡ bỏ cùng khách', 'Removed') : t('Giữ lại (còn khách khác dùng chung)', 'Kept (shared with another customer)');
  return { t, info, typed, code, busy, error, ready, progress, preview, active, remove, cancel, canCancel, modeText };
 },
 template: `<div data-role="customer-removal">
  <p v-if="error" role="alert">{{error}}</p>
  <template v-if="info">
   <p v-if="!info.enabled" data-role="remove-note" role="status">{{t('Tính năng gỡ bỏ khách hàng đang tắt trên máy chủ. Hộp thoại này chỉ để xem trước.','Customer removal is switched off on the server. This dialog is a preview only.')}}</p>
   <template v-if="preview && preview.username">
    <ul data-role="removal-tenants"><li v-for="x in preview.tenants" :key="x.tenantId">{{x.displayName}} · {{modeText(x.mode)}} · {{x.subscriptionCount}} {{t('thuê bao','subscriptions')}}</li></ul>
    <p>{{t('Sẽ gỡ','Will remove')}}: {{preview.subscriptionCount}} {{t('thuê bao','subscriptions')}}, {{preview.websiteCount}} website, {{preview.accountsDeleted}} {{t('người dùng phụ','sub-users')}}. {{t('Khách hàng bị đình chỉ và đăng xuất ngay; việc xóa chạy chậm theo lịch, không sao lưu.','The customer is suspended and signed out at once; deletion runs slowly on a schedule with no backup.')}}</p>
   </template>
   <p v-if="progress" data-role="removal-status">{{progress}}</p>
   <template v-if="info.enabled && !active">
    <label>{{t('Gõ lại tên đăng nhập để xác nhận','Type the username to confirm')}}<input v-model="typed" autocomplete="off" data-role="removal-typed"></label>
    <label v-if="info.mfaRequired">{{t('Mã xác thực','Authenticator code')}}<input v-model="code" inputmode="numeric" maxlength="6" autocomplete="one-time-code"></label>
    <div class="actions"><button type="button" data-action="confirm-remove" :disabled="busy||!ready" @click="remove">{{t('Có, gỡ bỏ','Yes, remove')}}</button></div>
   </template>
   <div v-if="canCancel(info)" class="actions"><button type="button" class="language" data-action="cancel-removal" :disabled="busy" @click="cancel">{{t('Hủy yêu cầu gỡ bỏ','Cancel removal')}}</button></div>
  </template>
  <p v-else-if="!error" role="status">{{t('Đang tải…','Loading…')}}</p>
 </div>`
};
