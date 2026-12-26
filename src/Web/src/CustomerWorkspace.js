import { computed, onMounted, onUnmounted, ref, watch } from 'vue';
import { explain, stateLabel } from './feedback.js';
import ContactPanel from './ContactPanel.js';

const isHostname = value => value.length <= 253 && value.includes('.') &&
 value.split('.').every(label => /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(label)) &&
 /[a-z]/.test(value.split('.').at(-1));

export default {
 components: { ContactPanel },
 props: { customer:Object, token:String, lang:String, domainOnly:Boolean, initialDomain:String, initialTemporary:Boolean },
 emits: ['back', 'manage', 'access', 'created', 'busy'],
 setup(props, { emit }) {
  const tab = ref('domains'), websites = ref([]), subscriptions = ref([]);
  const plans = ref([]), servers = ref([]), eligibleCount = ref(0), loading = ref(true), saving = ref(false);
  const loadError = ref(''), saveError = ref(''), notice = ref(''), search = ref('');
  const formOpen = ref(false), temporary = ref(props.initialTemporary), domain = ref(props.initialDomain || '');
  const subscriptionId = ref(''), planId = ref(''), preferredServer = ref(''), queuedRequest = ref(null);
  const pendingSubscription = ref(null);
  const controller = new AbortController();
  onUnmounted(() => controller.abort());
  watch(saving, value => emit('busy', value), { flush:'sync' });
  const t = (vi, en) => props.lang === 'vi' ? vi : en;
  const path = '/api/v1/tenants/' + encodeURIComponent(props.customer.tenantId);
  const suffix = ref('');
  const hostname = computed(() => {
   const value = domain.value.trim().toLowerCase();
   return temporary.value && value ? 'esc-' + suffix.value + '.' + value : value;
  });
  const filtered = computed(() => websites.value.filter(site =>
   site.hostname.toLowerCase().includes(search.value.trim().toLowerCase())));
  const availableSubscriptions = computed(() => subscriptions.value.filter(sub =>
   sub.status === 'active' && sub.quotaState === 'normal' &&
   (!sub.endsUtc || Date.parse(sub.endsUtc) > Date.now())));
  const server = computed(() => {
   const bound = subscriptions.value.find(sub => sub.subscriptionId === subscriptionId.value)?.serverId;
   return bound ? servers.value.find(item => item.serverId === bound) :
    servers.value.find(item => item.serverId === preferredServer.value) || servers.value[0];
  });
  const date = value => new Date(value).toLocaleDateString(t('vi-VN', 'en-US'));

  async function request(url, method = 'GET', body, extra) {
   const response = await fetch(url, {
    method, cache: 'no-store', signal: controller.signal,
    headers: { Authorization: 'Bearer ' + props.token, 'Content-Type': 'application/json', ...extra },
    body: body === undefined ? undefined : JSON.stringify(body)
   });
   if (!response.ok) {
    const details = await response.json().catch(() => null);
    const failure = Error(details?.code || 'HTTP ' + response.status);
    failure.status = response.status;
    failure.code = details?.code;
    throw failure;
   }
   return response.json();
  }

  async function refresh() {
   loading.value = true;
   loadError.value = '';
   try {
    websites.value = await request(path + '/websites');
    subscriptions.value = await request(path + '/subscriptions');
   } catch (error) {
    if (!controller.signal.aborted) loadError.value = explain(error, props.lang);
   } finally {
    loading.value = false;
   }
  }
  onMounted(async () => {
   await refresh();
   if (props.domainOnly && !controller.signal.aborted) await openForm();
  });

  async function openForm() {
   if (saving.value || formOpen.value) return;
   tab.value = 'domains';
   formOpen.value = true;
   suffix.value = crypto.randomUUID().slice(0, 8);
   saving.value = true;
   saveError.value = '';
   notice.value = '';
   try {
    const availablePlans = await request('/api/v1/admin/service-plans');
    const assigned = await request(path + '/website-servers');
    const fleet = await request('/api/v1/admin/servers/fleet');
    plans.value = availablePlans.filter(plan => plan.enabled);
    const usable = fleet.filter(item => item.policy ? item.health?.eligible === true :
      item.enabled && item.certificateAssigned && Date.now() - Date.parse(item.receivedUtc) <= 120_000);
    eligibleCount.value = usable.length;
    servers.value = usable.filter(item => assigned.some(entry => entry.enabled && entry.serverId === item.serverId));
    planId.value = plans.value.length === 1 ? plans.value[0].planId : '';
    subscriptionId.value = availableSubscriptions.value.length === 1
     ? availableSubscriptions.value[0].subscriptionId : '';
   } catch (error) {
    if (!controller.signal.aborted) saveError.value = explain(error, props.lang);
   } finally {
    saving.value = false;
   }
  }

  function closeForm() {
   if (saving.value || queuedRequest.value) return;
   formOpen.value = false;
   domain.value = '';
   temporary.value = false;
   if (props.domainOnly) emit('back');
  }

  async function createWebsite() {
   if (saving.value || !isHostname(hostname.value) || !eligibleCount.value ||
       (!subscriptionId.value && !planId.value)) return;
   saving.value = true;
   saveError.value = '';
   try {
    if (!subscriptionId.value) {
     if (pendingSubscription.value === 'unknown') {
      saveError.value = t('Làm mới danh sách thuê bao và chọn thuê bao đã tạo trước khi thử lại.','Refresh the subscriptions and select the existing subscription before retrying.');
      return;
     }
     try {
      const result = await request('/api/v1/admin/tenants/' +
       encodeURIComponent(props.customer.tenantId) + '/subscriptions', 'POST', {
        planId: planId.value, displayName: hostname.value.slice(0, 128)
       });
      subscriptions.value = [...subscriptions.value, {
       subscriptionId: result.subscriptionId, displayName: hostname.value,
       status: 'active', quotaState: 'normal'
      }];
      subscriptionId.value = result.subscriptionId;
     } catch (error) {
      if (!error.status || error.status >= 500) {
       pendingSubscription.value = 'unknown';
       await refresh();
      }
      throw error;
     }
    }
    queuedRequest.value ??= {
     key: crypto.randomUUID(),
     payload: { serverId: server.value?.serverId || 'auto', platform: 'windows',
      name: hostname.value.replaceAll('.', '-').slice(0, 63), hostname: hostname.value,
      port: 80, subscriptionId: subscriptionId.value }
    };
    await request(path + '/websites', 'POST', queuedRequest.value.payload,
     { 'Idempotency-Key': queuedRequest.value.key });
    queuedRequest.value = null;
    pendingSubscription.value = null;
    if (props.domainOnly) { emit('created', hostname.value); return; }
    search.value = '';
    notice.value = t('Đã xếp hàng tạo website. Theo dõi trạng thái xử lý bên dưới.',
     'Website creation queued. Track its status below.');
    formOpen.value = false;
    domain.value = '';
    temporary.value = false;
    await refresh();
   } catch (error) {
    if (error.status >= 400 && error.status < 500 && error.code !== 'idempotency_conflict') queuedRequest.value = null;
    if (!controller.signal.aborted) saveError.value = explain(error, props.lang);
   } finally {
    saving.value = false;
   }
  }
  return { tab, websites, subscriptions, plans, servers, loading, saving, loadError, saveError, notice,
   search, formOpen, temporary, domain, subscriptionId, planId, preferredServer, queuedRequest, pendingSubscription, eligibleCount,
   hostname, filtered, availableSubscriptions, server, date, t, stateLabel, refresh, openForm,
   closeForm, createWebsite, isHostname, manage: () => emit('manage') };
 },
 template:`<section class="customer-profile">
 <button v-if="!domainOnly" class="language" type="button" :disabled="saving" @click="$emit('back')">← {{t('Khách hàng','Customers')}}</button>
 <h2 v-if="!domainOnly">{{customer.customerName || customer.username}}</h2>
 <div :class="{'customer-profile-grid':!domainOnly}">
  <div>
   <div v-if="!domainOnly" class="actions" :aria-label="t('Thông tin hosting','Hosting information')">
    <button type="button" :class="{language:tab!=='domains'}" :aria-pressed="tab==='domains'" @click="tab='domains'">{{t('Tên miền','Domains')}}</button>
    <button type="button" :class="{language:tab!=='subscriptions'}" :aria-pressed="tab==='subscriptions'" @click="tab='subscriptions'">{{t('Thuê bao','Subscriptions')}}</button>
    <button type="button" class="language" :disabled="loading||saving" @click="refresh">{{t('Làm mới','Refresh')}}</button>
   </div>
   <p v-if="notice" class="notice" role="status">{{notice}}</p>
   <p v-if="loadError" role="alert">{{loadError}}</p>
   <div v-if="tab==='domains'">
    <div v-if="!domainOnly" class="customer-list-toolbar">
     <button type="button" :disabled="formOpen||loading" @click="openForm">+ {{t('Thêm miền','Add domain')}}</button>
     <label>{{t('Tìm tên miền','Find a domain')}}<input v-model="search" type="search"></label>
    </div>
    <form v-if="formOpen" class="onboarding onboarding-step" @submit.prevent="createWebsite">
     <h3>{{t('Thêm miền cho website mới','Add a domain for a new website')}}</h3>
     <fieldset :disabled="saving">
      <legend>{{t('Tên miền và thuê bao','Domain and subscription')}}</legend>
      <div class="domain-options">
       <label class="domain-option"><input type="radio" v-model="temporary" :value="false" :disabled="!!queuedRequest">{{t('Tên miền đã đăng ký','Registered domain')}}</label>
       <label class="domain-option"><input type="radio" v-model="temporary" :value="true" :disabled="!!queuedRequest">{{t('Tên miền tạm thời','Temporary domain')}}</label>
      </div>
      <label>{{temporary?t('Tên miền gốc bạn quản lý','Base domain you manage'):t('Tên miền','Domain')}}<input v-model.trim="domain" maxlength="253" placeholder="example.com" required :disabled="!!queuedRequest"></label>
      <p v-if="temporary&&domain">{{hostname}} · {{t('Cần trỏ DNS về máy chủ.','Point DNS to the server separately.')}}</p>
      <label>{{t('Không gian web','Web space')}}<select v-model="subscriptionId" :disabled="!!queuedRequest">
       <option value="">{{t('Tạo thuê bao mới','Create a new subscription')}}</option>
       <option v-for="sub in availableSubscriptions" :key="sub.subscriptionId" :value="sub.subscriptionId">{{sub.displayName}} {{sub.planCode}}</option>
      </select></label>
      <label v-if="!subscriptionId">{{t('Gói dịch vụ','Service plan')}}<select v-model="planId" required>
       <option value="">—</option><option v-for="plan in plans" :key="plan.planId" :value="plan.planId">{{plan.displayName}}</option>
      </select></label>
      <details>
       <summary>{{t('Thiết lập không gian web','Web space settings')}}</summary>
       <label v-if="servers.length>1">{{t('Máy chủ IIS','IIS server')}}
        <select v-model="preferredServer" :disabled="!!queuedRequest||!!subscriptions.find(s=>s.subscriptionId===subscriptionId)?.serverId">
         <option value="">{{t('Tự động chọn','Automatic')}}</option>
         <option v-for="item in servers" :key="item.serverId" :value="item.serverId">{{item.serverId}}</option>
        </select>
       </label>
       <p>{{t('Thiết lập FTPS/SFTP ở mục Truy cập tệp sau khi website được tạo.','Set up FTPS/SFTP in File Access after the website is provisioned.')}}</p>
      </details>
      <p v-if="!saving&&!eligibleCount" class="notice">{{t('Thuê bao cần máy chủ đủ điều kiện. Hãy kiểm tra phân bổ máy chủ và trạng thái Agent.','Check server assignments and Agent status for this subscription.')}}</p>
      <p v-if="saveError" role="alert">{{saveError}}</p>
      <div class="actions">
       <button :disabled="!server||!isHostname(hostname)||(!subscriptionId&&pendingSubscription==='unknown')">{{t('Thêm miền','Add domain')}}</button>
       <button type="button" class="language" :disabled="!!queuedRequest" @click="closeForm">{{t('Quay lại','Back')}}</button>
      </div>
     </fieldset>
    </form>
    <div v-if="!domainOnly&&filtered.length" class="table-wrap"><table><thead><tr>
     <th>{{t('Tên miền chính','Primary domain')}}</th><th>{{t('Ngày tạo','Created')}}</th><th>{{t('Máy chủ','Server')}}</th><th>{{t('Trạng thái tác vụ','Job status')}}</th>
    </tr></thead><tbody><tr v-for="site in filtered" :key="site.siteId">
     <td>{{site.hostname}}</td><td>{{date(site.createdUtc)}}</td><td>{{site.serverId}}</td><td>{{stateLabel(site.jobState,lang)}}</td>
    </tr></tbody></table></div>
    <p v-else-if="!domainOnly&&!loading&&!loadError">{{t('Chưa có website phù hợp.','No matching websites.')}}</p>
    <button v-if="!domainOnly&&websites.length" type="button" class="language" :disabled="saving" @click="manage">{{t('Quản lý website và tên miền phụ','Manage websites and subdomains')}}</button>
   </div>
   <div v-else class="table-wrap">
    <table v-if="subscriptions.length"><thead><tr><th>{{t('Thuê bao','Subscription')}}</th><th>{{t('Gói','Plan')}}</th><th>{{t('Trạng thái','Status')}}</th><th>Website</th></tr></thead>
     <tbody><tr v-for="sub in subscriptions" :key="sub.subscriptionId"><td>{{sub.displayName}}</td><td>{{sub.planName||sub.planCode}}</td><td>{{stateLabel(sub.status,lang)}}</td><td>{{sub.websiteCount}}</td></tr></tbody>
    </table>
    <p v-else-if="!loading&&!loadError">{{t('Chưa có thuê bao.','No subscriptions.')}}</p>
   </div>
  </div>
  <aside v-if="!domainOnly" class="customer-profile-card">
   <contact-panel :key="customer.accountId" :token="token" :lang="lang" :account-id="customer.accountId" :title="t('Thông tin tài khoản','Account details')"
    :rows="[[t('Tên đăng nhập','Username'),customer.username],[t('Ngày tạo','Created'),date(customer.createdUtc)],[t('Trạng thái','Status'),customer.enabled?t('Hoạt động','Active'):t('Đã khóa','Disabled')]]"/>
   <button type="button" class="language" :disabled="saving" @click="$emit('access')">{{t('Quản lý quyền truy cập','Manage access')}}</button>
  </aside>
 </div>
 </section>`
};
