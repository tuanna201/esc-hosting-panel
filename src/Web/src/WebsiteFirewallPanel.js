import {explain} from './feedback.js';
import { computed, onMounted, ref } from 'vue';

const copy = {
  vi: {
    title: 'Firewall website', close: 'Đóng', refresh: 'Tải lại', local: 'IP riêng của IIS', remote: 'IP hoặc CIDR cần chặn',
    add: 'Đưa quy tắc chặn vào hàng đợi', empty: 'Chưa có quy tắc.', actions: 'Thao tác', requested: 'Yêu cầu',
    appliedLabel: 'Agent đã áp dụng', state: 'Trạng thái', enable: 'Chặn', disable: 'Tắt chặn', remove: 'Gỡ quy tắc',
    queued: 'Đang chờ', leased: 'Agent đã nhận', applied: 'Đã áp dụng', failed: 'Lỗi khi áp dụng',
    needsAttention: 'Hết hạn chờ Agent', retry: 'Thử lại', accepted: 'Đã ghi yêu cầu. Tải lại để xem kết quả Agent.',
    scope: 'Áp dụng cho TCP 80/443 trên IP riêng của IIS đã cấu hình cho máy này.',
    confirm: 'Gỡ quy tắc chặn này?', failure: 'Không thực hiện được yêu cầu', conflict: 'Kiểm tra IP IIS, Agent và trạng thái quy tắc.'
  },
  en: {
    title: 'Website firewall', close: 'Close', refresh: 'Refresh', local: 'Dedicated IIS IP', remote: 'IP address or CIDR to block',
    add: 'Queue IP block', empty: 'No rules yet.', actions: 'Actions', requested: 'Requested',
    appliedLabel: 'Applied by Agent', state: 'State', enable: 'Block', disable: 'Disable block', remove: 'Remove rule',
    queued: 'Queued', leased: 'Claimed by Agent', applied: 'Applied', failed: 'Failed',
    needsAttention: 'Agent lease expired', retry: 'Retry', accepted: 'Request recorded. Refresh to see the Agent result.',
    scope: 'Rules apply to TCP 80/443 on the dedicated IIS IP configured for this server.',
    confirm: 'Remove this block rule?', failure: 'Request failed', conflict: 'Check the IIS IP, Agent enrollment and rule state.'
  }
};

export default {
  props: { serverId: { type: String, required: true }, token: { type: String, required: true }, lang: { type: String, required: true } },
  emits: ['close'],
  setup(props) {
    const text = computed(() => copy[props.lang] ?? copy.en);
    const rules = ref([]), localAddress = ref(''), remoteAddress = ref('');
    const busy = ref(false), loaded = ref(false), error = ref(''), notice = ref('');
    let draft = null;
    const url = '/api/v1/admin/servers/' + encodeURIComponent(props.serverId) + '/website-firewall';

    async function load() {
      const response = await fetch(url, { headers: { Authorization: 'Bearer ' + props.token }, cache: 'no-store' });
      if (!response.ok) throw Error('HTTP ' + response.status);
      rules.value = await response.json();
      loaded.value = true;
    }

    async function run(request) {
      if (busy.value) return;
      busy.value = true;
      error.value = '';
      notice.value = '';
      try { await request(); }
      catch (err) { error.value = err.message===text.value.conflict?err.message:explain(err,props.lang); }
      finally { busy.value = false; }
    }

    async function change(rule, action) {
      const response = await fetch(url + '/' + rule.ruleId, {
        method: 'PUT',
        headers: { Authorization: 'Bearer ' + props.token, 'Content-Type': 'application/json' },
        body: JSON.stringify({ localAddress: rule.localAddress, remoteAddress: rule.remoteAddress, action })
      });
      if (response.status === 409) throw Error(text.value.conflict);
      if (!response.ok) throw Error('HTTP ' + response.status);
      notice.value = text.value.accepted;
    }

    function create() {
      return run(async () => {
        const local = localAddress.value.trim(), remote = remoteAddress.value.trim();
        if (draft?.localAddress !== local || draft?.remoteAddress !== remote)
          draft = { ruleId: crypto.randomUUID(), localAddress: local, remoteAddress: remote };
        await change(draft, 'enable');
        draft = null;
        remoteAddress.value = '';
        await load();
      });
    }

    function update(rule, action) {
      if (action === 'remove' && !window.confirm(text.value.confirm)) return;
      return run(async () => { await change(rule, action); await load(); });
    }

    function availableActions(rule) {
      if (rule.state === 'queued' || rule.state === 'leased') return [];
      if (rule.state === 'needsAttention') return [{ action: rule.requestedAction, label: text.value.retry }];
      return (rule.appliedAction === 'enable' ? ['disable', 'remove'] : ['enable', 'remove'])
        .map(action => ({ action, label: text.value[action] }));
    }

    onMounted(() => run(load));
    return { text, rules, localAddress, remoteAddress, busy, loaded, error, notice, load, run, create, update, availableActions };
  },
  template: `
    <div>
      <h3>{{text.title}} · {{serverId}}</h3>
      <p>{{text.scope}}</p>
      <form v-if="loaded" @submit.prevent="create">
        <div class="fields">
          <label>{{text.local}}<input v-model="localAddress" maxlength="45" required :disabled="busy"></label>
          <label>{{text.remote}}<input v-model="remoteAddress" maxlength="49" required :disabled="busy"></label>
        </div>
        <button :disabled="busy">{{text.add}}</button>
      </form>
      <p v-if="error" role="alert">{{error}}</p>
      <p v-if="notice" role="status">{{notice}}</p>
      <div v-if="rules.length" class="table-wrap">
        <table>
          <thead><tr><th>{{text.local}}</th><th>{{text.remote}}</th><th>{{text.requested}}</th><th>{{text.appliedLabel}}</th><th>{{text.state}}</th><th>{{text.actions}}</th></tr></thead>
          <tbody>
            <tr v-for="rule in rules" :key="rule.ruleId">
              <td>{{rule.localAddress}}</td><td>{{rule.remoteAddress}}</td><td>{{text[rule.requestedAction]}}</td>
              <td>{{text[rule.appliedAction] || '—'}}</td><td>{{text[rule.state] || rule.state}}</td>
              <td><div class="actions"><button v-for="item in availableActions(rule)" :key="item.action" type="button" :disabled="busy" @click="update(rule,item.action)">{{item.label}}</button></div></td>
            </tr>
          </tbody>
        </table>
      </div>
      <p v-else-if="loaded">{{text.empty}}</p>
      <div class="actions">
        <button type="button" :disabled="busy" @click="run(load)">{{text.refresh}}</button>
        <button type="button" :disabled="busy" @click="$emit('close')">{{text.close}}</button>
      </div>
    </div>
  `
};
