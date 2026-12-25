import { onMounted, onUnmounted, ref } from 'vue';

export const THRESHOLD_LABEL = { 0: ['Đã hết hạn', 'Expired'], 1: ['Còn ≤1 ngày', '≤1 day left'], 7: ['Còn ≤7 ngày', '≤7 days left'], 14: ['Còn ≤14 ngày', '≤14 days left'], 30: ['Còn ≤30 ngày', '≤30 days left'] };
export const thresholdLabel = (d, lang) => (THRESHOLD_LABEL[d] || [String(d), String(d)])[lang === 'vi' ? 0 : 1];

// Alert Center section: one notice per website certificate and threshold (30/14/7/1 days, expired). Admin only.
export default {
 props: ['token', 'lang'],
 setup(props) {
  const rows = ref([]), error = ref(''), busy = ref(false);
  const t = (vi, en) => props.lang === 'vi' ? vi : en;
  const controller = new AbortController();
  onUnmounted(() => controller.abort());
  const headers = () => ({ Authorization: 'Bearer ' + props.token });
  async function load() {
   try {
    const r = await fetch('/api/v1/admin/ssl-notices', { headers: headers(), cache: 'no-store', signal: controller.signal });
    if (!r.ok) throw new Error('HTTP ' + r.status);
    rows.value = await r.json(); error.value = '';
   } catch (e) { if (e?.name !== 'AbortError') error.value = t('Không tải được thông báo SSL.', 'Could not load SSL notices.'); }
  }
  async function acknowledge(row) {
   if (busy.value) return;
   busy.value = true;
   try {
    const r = await fetch('/api/v1/admin/ssl-notices/' + encodeURIComponent(row.noticeId) + '/acknowledge', { method: 'POST', headers: headers(), cache: 'no-store' });
    if (!r.ok && r.status !== 404) throw new Error('HTTP ' + r.status);
    await load();
   } catch (e) { error.value = t('Không xác nhận được.', 'Could not acknowledge.'); }
   finally { busy.value = false; }
  }
  onMounted(load);
  const date = v => new Date(v).toLocaleDateString(props.lang === 'vi' ? 'vi-VN' : 'en-US');
  return { rows, error, busy, acknowledge, t, date, thresholdLabel };
 },
 template: `<section data-page="ssl-notices"><h3>{{t('Chứng chỉ SSL sắp hết hạn','SSL certificates about to expire')}}</h3>
 <p class="notice">{{t('Mỗi chứng chỉ chỉ có một thông báo cho mỗi mốc (30, 14, 7, 1 ngày, đã hết hạn). Gia hạn thành công sẽ tự gỡ thông báo cũ. Chỉ hiển thị trong panel, không gửi email.','Each certificate gets one notice per threshold (30, 14, 7, 1 days, expired). A successful renewal retires old notices. Shown in the panel only; no email is sent.')}}</p>
 <p v-if="error" role="alert">{{error}}</p>
 <div v-if="rows.length" class="table-wrap"><table><thead><tr><th>{{t('Tên miền','Domain')}}</th><th>{{t('Khách hàng','Customer')}}</th><th>{{t('Mức','Level')}}</th><th>{{t('Hết hạn','Expires')}}</th><th></th></tr></thead><tbody>
  <tr v-for="r in rows" :key="r.noticeId"><td><strong>{{r.hostname}}</strong></td><td>{{r.customerName}}<br><small>{{r.tenantId}}</small></td><td>{{thresholdLabel(r.thresholdDays,lang)}}</td><td>{{date(r.notAfterUtc)}}</td>
  <td><button type="button" class="language" :disabled="busy" @click="acknowledge(r)">{{t('Đã xem','Acknowledge')}}</button></td></tr></tbody></table></div>
 <p v-else-if="!error">{{t('Không có chứng chỉ nào cần chú ý.','No certificates need attention.')}}</p></section>`
};
