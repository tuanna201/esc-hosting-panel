import { onMounted, onUnmounted, ref } from 'vue';

const MESSAGES = {
 'too-large': ['Tệp quá lớn (PFX tối đa 64 KB, PEM tối đa 32 KB mỗi phần).', 'File too large (PFX up to 64 KB, PEM up to 32 KB each).'],
 'invalid-format': ['Không đọc được chứng chỉ hoặc khóa riêng. Kiểm tra định dạng PFX/PEM và mật khẩu PFX. Khóa PEM không được mã hóa.', 'Could not read the certificate or private key. Check the PFX/PEM format and the PFX password. PEM keys must not be encrypted.'],
 'missing-key': ['Thiếu khóa riêng.', 'The private key is missing.'],
 'key-mismatch': ['Khóa riêng không khớp với chứng chỉ.', 'The private key does not match the certificate.'],
 'domain-mismatch': ['Chứng chỉ không bao gồm tên miền chính của website này.', 'The certificate does not cover this website\'s primary domain.'],
 'expired': ['Chứng chỉ đã hết hạn hoặc còn dưới 1 ngày.', 'The certificate has expired or has less than a day left.'],
 'not-yet-valid': ['Chứng chỉ chưa có hiệu lực.', 'The certificate is not valid yet.'],
 'weak-key': ['Khóa quá yếu (cần RSA ≥ 2048 bit hoặc ECDSA P-256 trở lên, không dùng SHA-1).', 'The key is too weak (RSA 2048+ or ECDSA P-256+, no SHA-1).'],
 'ca-certificate': ['Đây là chứng chỉ CA, không phải chứng chỉ máy chủ.', 'This is a CA certificate, not a server certificate.'],
 'wrong-usage': ['Chứng chỉ không dùng cho máy chủ web (thiếu serverAuth).', 'The certificate is not for web servers (serverAuth missing).'],
 'chain-untrusted': ['Chuỗi chứng chỉ không được tin cậy. Thêm chứng chỉ trung gian (CA bundle) hoặc dùng chứng chỉ từ CA công cộng.', 'The certificate chain is not trusted. Add the intermediate (CA bundle) or use a certificate from a public CA.'],
 'invalid-request': ['Chọn một tệp PFX hoặc nhập chứng chỉ PEM kèm khóa riêng.', 'Provide either a PFX file or a PEM certificate with its private key.'],
 'conflict': ['Đang bật SSL tự động hoặc đã có một yêu cầu chứng chỉ đang chờ. Tắt SSL tự động hoặc hủy yêu cầu trước.', 'Automatic SSL is on or another certificate request is pending. Turn automatic SSL off or cancel the pending request first.'],
 'off': ['Tính năng tải chứng chỉ riêng đang tắt trên máy chủ panel.', 'Custom certificate upload is switched off on the panel server.']
};
export const uploadErrorText = (code, lang) => (MESSAGES[code] || ['Không tải được chứng chỉ.', 'Could not upload the certificate.'])[lang === 'vi' ? 0 : 1];

export function bytesToBase64(bytes) {
 let s = '';
 for (let i = 0; i < bytes.length; i += 0x8000) s += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
 return btoa(s);
}

// Customer form for uploading an own certificate. Secrets live only in local refs and are wiped after every attempt.
export default {
 props: ['token', 'tenant', 'siteId', 'lang'],
 emits: ['uploaded'],
 setup(props, { emit }) {
  const available = ref(null), busy = ref(false), message = ref(''), failed = ref(false);
  const mode = ref('pfx'), pfxFile = ref(null), pfxPassword = ref(''), certPem = ref(''), keyPem = ref(''), chainPem = ref('');
  const t = (vi, en) => props.lang === 'vi' ? vi : en;
  const controller = new AbortController();
  onUnmounted(() => { controller.abort(); wipe(); });
  const base = () => '/api/v1/tenants/' + encodeURIComponent(props.tenant) + '/websites/' + encodeURIComponent(props.siteId) + '/ssl-upload';
  const headers = () => ({ Authorization: 'Bearer ' + props.token, 'Content-Type': 'application/json' });
  function wipe() { pfxFile.value = null; pfxPassword.value = ''; certPem.value = ''; keyPem.value = ''; chainPem.value = ''; }
  onMounted(async () => {
   try {
    const r = await fetch(base(), { headers: headers(), cache: 'no-store', signal: controller.signal });
    available.value = r.ok ? (await r.json()).available === true : false;
   } catch { available.value = false; }
  });
  function pickPfx(e) { pfxFile.value = e.target.files?.[0] || null; }
  async function readInto(e, which) { const f = e.target.files?.[0]; if (!f || f.size > 40000) return; const text = await f.text(); if (which === 'cert') certPem.value = text; else if (which === 'key') keyPem.value = text; else chainPem.value = text; }
  async function submit() {
   if (busy.value) return;
   busy.value = true; message.value = ''; failed.value = false;
   try {
    const body = {};
    if (mode.value === 'pfx') {
     if (!pfxFile.value || pfxFile.value.size > 65536) throw Object.assign(new Error('x'), { code: pfxFile.value ? 'too-large' : 'invalid-request' });
     body.pfxBase64 = bytesToBase64(new Uint8Array(await pfxFile.value.arrayBuffer()));
     body.pfxPassword = pfxPassword.value;
    } else { body.certificatePem = certPem.value; body.privateKeyPem = keyPem.value; if (chainPem.value.trim()) body.chainPem = chainPem.value; }
    const r = await fetch(base(), { method: 'POST', headers: headers(), body: JSON.stringify(body), cache: 'no-store' });
    if (r.status === 501) throw Object.assign(new Error('off'), { code: 'off' });
    if (r.status === 409) throw Object.assign(new Error('conflict'), { code: 'conflict' });
    if (r.status === 413) throw Object.assign(new Error('big'), { code: 'too-large' });
    if (r.status === 400) throw Object.assign(new Error('bad'), { code: (await r.json().catch(() => ({}))).error });
    if (!r.ok) throw new Error('HTTP ' + r.status);
    message.value = t('Đã nhận chứng chỉ. Agent sẽ cài vào IIS trong ít phút; trạng thái hiển thị ở danh sách lệnh SSL.', 'Certificate accepted. The Agent will install it into IIS shortly; watch the SSL order list for the result.');
    emit('uploaded');
   } catch (e) { failed.value = true; message.value = uploadErrorText(e.code, props.lang); }
   finally { wipe(); busy.value = false; }
  }
  async function cancel() {
   if (busy.value) return;
   busy.value = true; failed.value = false;
   try {
    const r = await fetch(base(), { method: 'DELETE', headers: headers(), cache: 'no-store' });
    message.value = r.status === 204 ? t('Đã hủy yêu cầu đang chờ.', 'Pending request cancelled.') : t('Không có yêu cầu nào đang chờ để hủy.', 'There is no pending request to cancel.');
    if (r.status === 204) emit('uploaded');
   } catch { failed.value = true; message.value = t('Không hủy được.', 'Could not cancel.'); }
   finally { busy.value = false; }
  }
  return { available, busy, message, failed, mode, pfxPassword, certPem, keyPem, chainPem, t, pickPfx, readInto, submit, cancel };
 },
 template: `<div data-role="ssl-upload"><h4>{{t('Dùng chứng chỉ riêng','Use your own certificate')}}</h4>
 <p v-if="available===false" class="notice">{{t('Tính năng tải chứng chỉ riêng chưa được quản trị viên bật.','Custom certificate upload has not been enabled by an administrator.')}}</p>
 <form v-else-if="available" @submit.prevent="submit" autocomplete="off">
  <p class="notice">{{t('Khóa riêng chỉ được dùng để cài vào IIS, được mã hóa khi chờ và xóa ngay khi Agent nhận. Không dùng cùng lúc với SSL tự động.','The private key is only used to install into IIS, is encrypted while waiting and deleted as soon as the Agent picks it up. Do not combine with automatic SSL.')}}</p>
  <label>{{t('Định dạng','Format')}}<select v-model="mode"><option value="pfx">PFX / PKCS#12</option><option value="pem">PEM (cert + key)</option></select></label>
  <template v-if="mode==='pfx'"><label>{{t('Tệp PFX (≤ 64 KB)','PFX file (≤ 64 KB)')}}<input type="file" accept=".pfx,.p12" @change="pickPfx"></label>
   <label>{{t('Mật khẩu PFX','PFX password')}}<input type="password" v-model="pfxPassword" autocomplete="new-password"></label></template>
  <template v-else><label>{{t('Chứng chỉ (PEM, có thể kèm chuỗi)','Certificate (PEM, may include the chain)')}}<textarea v-model="certPem" rows="4" spellcheck="false" autocomplete="off"></textarea></label><input type="file" accept=".pem,.crt,.cer" :aria-label="t('Chọn tệp chứng chỉ','Choose certificate file')" @change="readInto($event,'cert')">
   <label>{{t('Khóa riêng (PEM, không mã hóa)','Private key (PEM, unencrypted)')}}<textarea v-model="keyPem" rows="4" spellcheck="false" autocomplete="off"></textarea></label>
   <label>{{t('CA bundle / chứng chỉ trung gian (không bắt buộc)','CA bundle / intermediates (optional)')}}<textarea v-model="chainPem" rows="3" spellcheck="false" autocomplete="off"></textarea></label></template>
  <div class="actions"><button type="submit" :disabled="busy">{{t('Tải lên và cài đặt','Upload and install')}}</button><button type="button" :disabled="busy" @click="cancel">{{t('Hủy yêu cầu đang chờ','Cancel pending request')}}</button></div>
 </form>
 <p v-if="message" :role="failed?'alert':'status'" :class="failed?'warn':''">{{message}}</p></div>`
};
