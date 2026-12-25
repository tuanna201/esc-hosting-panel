import { onMounted, onUnmounted, ref } from 'vue';
import { explain } from './feedback.js';
import ContactFields from './ContactFields.js';
import { COUNTRIES, contactPayload, emptyContact, fromServer, validateContact } from './contactProfile.js';

// "Thông tin chung" panel with "Chỉnh sửa thông tin liên hệ" for one customer or reseller account (admin-only API).
// `rows` are extra read-only [label, value] pairs the page already knows (username, created, status).
export default {
 components: { ContactFields },
 props: { token: String, lang: String, accountId: String, rows: { type: Array, default: () => [] }, title: String },
 setup(props) {
  const t = (vi, en) => props.lang === 'vi' ? vi : en;
  const profile = ref(null), loaded = ref(false), editing = ref(false), draft = ref(emptyContact()), errors = ref({});
  const busy = ref(false), error = ref(''), notice = ref('');
  const scope = new AbortController();
  onUnmounted(() => scope.abort());
  const path = () => '/api/v1/admin/accounts/' + encodeURIComponent(props.accountId) + '/contact';
  async function call(method, body) {
   const response = await fetch(path(), { method, cache: 'no-store', signal: scope.signal,
    headers: { Authorization: 'Bearer ' + props.token, 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body) });
   if (!response.ok) throw Object.assign(Error('HTTP ' + response.status), { status: response.status });
   return response.status === 204 ? null : response.json();
  }
  async function load() {
   error.value = '';
   try { const data = await call('GET'); profile.value = data ? fromServer(data) : null; loaded.value = true; }
   catch (e) { if (!scope.signal.aborted) error.value = explain(e, props.lang); }
  }
  onMounted(load);
  const country = code => { const c = COUNTRIES.find(x => x[0] === code); return c ? (props.lang === 'vi' ? c[1] : c[2]) : code; };
  function startEdit() { draft.value = profile.value ? { ...profile.value } : emptyContact(); errors.value = {}; error.value = ''; notice.value = ''; editing.value = true; }
  async function save() {
   if (busy.value) return false;
   errors.value = validateContact(draft.value);
   if (Object.keys(errors.value).length) return false;
   busy.value = true; error.value = '';
   try { await call('PUT', contactPayload(draft.value)); editing.value = false; notice.value = t('Đã lưu thông tin liên hệ.', 'Contact information saved.'); await load(); return true; }
   catch (e) { if (!scope.signal.aborted) error.value = explain(e, props.lang); return false; }
   finally { if (!scope.signal.aborted) busy.value = false; }
  }
  return { t, profile, loaded, editing, draft, errors, busy, error, notice, country, startEdit, save, cancel: () => { editing.value = false; error.value = ''; } };
 },
 template: `<section class="plesk-panel contact-panel"><h3>{{title||t('Thông tin chung','General information')}}</h3>
  <form v-if="editing" class="plesk-form" novalidate @submit.prevent="save">
   <contact-fields v-model="draft" :lang="lang" :errors="errors" :disabled="busy"/>
   <p v-if="error" role="alert">{{error}}</p>
   <div class="actions"><button :disabled="busy" data-action="save-contact">{{t('Đồng ý','OK')}}</button><button type="button" class="language" :disabled="busy" @click="cancel">{{t('Hủy bỏ','Cancel')}}</button></div>
  </form>
  <template v-else>
   <dl>
    <template v-if="profile"><dt>{{t('Tên liên hệ','Contact name')}}</dt><dd>{{profile.contactName}}</dd>
     <dt>{{t('Địa chỉ email','Email address')}}</dt><dd>{{profile.email}}</dd>
     <template v-if="profile.company"><dt>{{t('Tên công ty','Company name')}}</dt><dd>{{profile.company}}</dd></template>
     <template v-if="profile.phone"><dt>{{t('Số điện thoại','Phone')}}</dt><dd>{{profile.phone}}</dd></template>
     <template v-if="profile.address||profile.city||profile.stateProvince||profile.postalCode||profile.country"><dt>{{t('Địa chỉ','Address')}}</dt>
      <dd style="white-space:pre-line">{{[profile.address,[profile.city,profile.stateProvince,profile.postalCode].filter(Boolean).join(', '),profile.country&&country(profile.country)].filter(Boolean).join('\\n')}}</dd></template>
     <template v-if="profile.extraInfo"><dt>{{t('Thông tin bổ sung','Additional information')}}</dt><dd style="white-space:pre-line">{{profile.extraInfo}}</dd></template></template>
    <template v-else-if="loaded"><dt>{{t('Thông tin liên hệ','Contact information')}}</dt><dd>{{t('Chưa nhập','Not entered')}}</dd></template>
    <template v-for="row in rows" :key="row[0]"><dt>{{row[0]}}</dt><dd>{{row[1]}}</dd></template>
    <template v-if="profile?.ownerDescription"><dt>{{t('Mô tả của chủ sở hữu','Owner description')}}</dt><dd style="white-space:pre-line">{{profile.ownerDescription}}</dd></template>
   </dl>
   <p v-if="notice" role="status">{{notice}}</p><p v-if="error" role="alert">{{error}}</p>
   <button type="button" class="linklike" data-action="edit-contact" :disabled="!loaded" @click="startEdit">{{t('Chỉnh sửa thông tin liên hệ','Edit contact information')}}</button>
  </template>
 </section>`
};
