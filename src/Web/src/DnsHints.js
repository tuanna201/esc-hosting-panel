import { onMounted, onUnmounted, ref, watch } from 'vue';

// Read-only list of DNS records to create at the customer's DNS provider. The panel never edits DNS.
export default {
 props: ['token', 'tenant', 'siteId', 'lang'],
 setup(props) {
  const data = ref(null), error = ref('');
  const t = (vi, en) => props.lang === 'vi' ? vi : en;
  const controller = new AbortController();
  onUnmounted(() => controller.abort());
  async function load() {
   try {
    const r = await fetch('/api/v1/tenants/' + encodeURIComponent(props.tenant) + '/websites/' + encodeURIComponent(props.siteId) + '/dns-hints', { headers: { Authorization: 'Bearer ' + props.token }, cache: 'no-store', signal: controller.signal });
    if (!r.ok) throw new Error('HTTP ' + r.status);
    data.value = await r.json(); error.value = '';
   } catch (e) { if (e?.name !== 'AbortError') error.value = t('Không tải được gợi ý DNS.', 'Could not load the DNS hints.'); }
  }
  onMounted(load);
  watch(() => props.siteId, load);
  return { data, error, t };
 },
 template: `<div data-role="dns-hints"><h4>{{t('Bản ghi DNS cần tạo','DNS records to create')}}</h4>
 <p v-if="error" role="alert">{{error}}</p>
 <template v-else-if="data">
  <p class="notice">{{t('DNS do nhà cung cấp tên miền của bạn quản lý; panel chỉ gợi ý, không sửa DNS. Email (MX/SPF) cũng ở nhà cung cấp email của bạn.','DNS is managed at your domain provider; the panel only suggests records and never edits DNS. Email records (MX/SPF) belong to your mail provider.')}}</p>
  <p v-if="!data.configured" class="notice">{{t('Quản trị viên chưa khai báo địa chỉ IP máy chủ nên chưa có bản ghi A để gợi ý.','The administrator has not set the server IP addresses yet, so there is no A record to suggest.')}}</p>
  <ul v-if="data.records.length" style="list-style:none;padding:0;margin:0"><li v-for="r in data.records" :key="r.type+r.name+r.value" style="overflow-wrap:anywhere"><code>{{r.type}}</code> <strong>{{r.name}}</strong> → <code>{{r.value}}</code></li></ul>
 </template></div>`
};
