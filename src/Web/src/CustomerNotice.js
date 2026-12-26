import { computed, onMounted, onUnmounted, ref, watch } from 'vue';
import { MAX_BODY, MAX_SUBJECT, noticeError, noticeReady, noticeResultText } from './customerNotice.js';

// Admin-only: e-mail an announcement to the selected customers, or to every customer with an e-mail address.
// Hidden unless the server flag ESC_PANEL_BULK_NOTICE is on. The person must type the exact recipient count they were shown.
export default {
 props: ['token', 'lang', 'selected'],
 setup(props) {
  const vi = () => props.lang === 'vi';
  const t = (a, b) => vi() ? a : b;
  const support = ref(null), open = ref(false), scope = ref('selected');
  const subject = ref(''), body = ref(''), audience = ref(null), confirmed = ref(''), code = ref('');
  const busy = ref(false), error = ref(''), result = ref(null);
  const controller = new AbortController();
  onUnmounted(() => controller.abort());
  async function call(url, method, payload) {
   const r = await fetch(url, { method, headers: { Authorization: 'Bearer ' + props.token, 'Content-Type': 'application/json' }, cache: 'no-store', signal: controller.signal, body: payload ? JSON.stringify(payload) : undefined });
   if (!r.ok) { const b = await r.json().catch(() => ({})); throw Object.assign(new Error('HTTP ' + r.status), { status: r.status, code: b.code }); }
   return r.json();
  }
  const target = () => scope.value === 'all' ? { all: true } : { accountIds: props.selected };
  async function refresh() {
   audience.value = null; confirmed.value = '';
   try { audience.value = await call('/api/v1/admin/notices/preview', 'POST', target()); error.value = ''; }
   catch (e) { if (e?.name !== 'AbortError') error.value = noticeError(e.status ?? 0, e.code, vi()); }
  }
  async function send() {
   if (busy.value) return;
   busy.value = true; error.value = ''; result.value = null;
   try {
    result.value = await call('/api/v1/admin/notices/send', 'POST', { ...target(), subject: subject.value, body: body.value, expectedCount: audience.value.recipients, totpCode: code.value.trim() || null });
    code.value = ''; confirmed.value = '';
   } catch (e) { if (e?.name !== 'AbortError') { error.value = noticeError(e.status ?? 0, e.code, vi()); if (e.code === 'count_changed') await refresh(); } }
   finally { busy.value = false; }
  }
  function show() { open.value = true; result.value = null; scope.value = props.selected?.length ? 'selected' : 'all'; refresh(); }
  watch(scope, () => { if (open.value) refresh(); });
  onMounted(async () => { try { support.value = await call('/api/v1/admin/notices/support', 'GET'); } catch { support.value = null; } });
  const ready = computed(() => noticeReady({ subject: subject.value, body: body.value, audience: audience.value, confirmed: confirmed.value, mfaRequired: support.value?.mfaRequired, code: code.value, support: support.value }));
  const resultText = computed(() => noticeResultText(result.value, vi()));
  return { t, support, open, scope, subject, body, audience, confirmed, code, busy, error, ready, result, resultText, show, send, MAX_SUBJECT, MAX_BODY };
 },
 template: `<span v-if="support&&support.enabled" data-role="customer-notice">
  <button type="button" class="language" data-action="send-notice" @click="show">{{t('Gửi thông báo','Send notice')}}</button>
  <div v-if="open" class="plesk-drawer-backdrop" data-dialog="customer-notice" @click.self="open=false"><form class="plesk-drawer onboarding-step" role="dialog" @submit.prevent>
   <h3>{{t('Gửi thông báo cho khách hàng','E-mail an announcement to customers')}}</h3>
   <p v-if="!support.mailConfigured" role="status">{{t('Chưa cấu hình email gửi đi: vào Cài đặt → Cài đặt email trước.','Outgoing e-mail is not configured yet: set it up under Settings → E-mail settings first.')}}</p>
   <label><input type="radio" v-model="scope" value="selected" :disabled="!selected||!selected.length"> {{t('Các khách hàng đã chọn','Selected customers')}} ({{selected?selected.length:0}})</label>
   <label><input type="radio" v-model="scope" value="all"> {{t('Mọi khách hàng đang hoạt động có email','All active customers with an e-mail')}}</label>
   <p v-if="audience" data-role="notice-audience">{{t('Người nhận','Recipients')}}: <strong>{{audience.recipients}}</strong>; {{t('không có email, bỏ qua','without e-mail, skipped')}}: {{audience.withoutEmail}}<span v-if="audience.tooMany"> · {{t('quá nhiều, tối đa','too many, max')}} {{audience.max}}</span></p>
   <label>{{t('Tiêu đề','Subject')}}<input v-model="subject" :maxlength="MAX_SUBJECT"></label>
   <label>{{t('Nội dung (văn bản thuần, không có liên kết hay định dạng)','Message (plain text, no links or formatting)')}}<textarea v-model="body" rows="6" :maxlength="MAX_BODY"></textarea></label>
   <p>⚠ {{t('Email đã gửi không thu hồi được. Panel không lưu nội dung hay địa chỉ nhận trong nhật ký.','Sent e-mail cannot be recalled. The panel does not store the text or addresses in its log.')}}</p>
   <label>{{t('Gõ lại số người nhận để xác nhận','Type the recipient count to confirm')}}<input v-model="confirmed" inputmode="numeric" data-role="notice-confirm"></label>
   <label v-if="support.mfaRequired">{{t('Mã xác thực','Authenticator code')}}<input v-model="code" inputmode="numeric" maxlength="6" autocomplete="one-time-code"></label>
   <p v-if="error" role="alert">{{error}}</p><p v-if="resultText" role="status" data-role="notice-result">{{resultText}}</p>
   <div class="actions"><button type="button" data-action="confirm-send-notice" :disabled="busy||!ready" @click="send">{{t('Gửi','Send')}}</button><button type="button" class="language" @click="open=false">{{t('Đóng','Close')}}</button></div>
  </form></div></span>`
};
