import { ref, watch } from 'vue';

export function useJobDetail(tenant, token, jobs, request = fetch) {
  const selected = ref(null), loading = ref(false), error = ref('');
  let generation = 0;

  function closeDetail() {
    generation++;
    selected.value = null;
    loading.value = false;
    error.value = '';
  }
  watch([tenant, token, jobs], closeDetail, { flush: 'sync' });

  async function showDetail(id) {
    if (!token.value || !tenant.value || !jobs.value) return;
    const current = ++generation;
    selected.value = id;
    loading.value = true;
    error.value = '';
    try {
      const url = '/api/v1/tenants/' + encodeURIComponent(tenant.value) + '/jobs/' + encodeURIComponent(id);
      const response = await request(url, { headers: { Authorization: 'Bearer ' + token.value } });
      if (!response.ok) throw new Error('HTTP ' + response.status);
      const data = await response.json();
      if (current !== generation) return;
      const index = jobs.value.findIndex(job => job.jobId === id);
      if (index < 0 || data.jobId !== id) throw new Error();
      jobs.value[index] = data;
    } catch (e) {
      if (current === generation) error.value = /^HTTP \d{3}$/.test(e.message) ? e.message : 'failure';
    } finally {
      if (current === generation) loading.value = false;
    }
  }
  return { selected, loading, error, showDetail, closeDetail };
}
