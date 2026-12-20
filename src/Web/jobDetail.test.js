import test from 'node:test';
import assert from 'node:assert/strict';
import { ref } from 'vue';
import { useJobDetail } from './src/jobDetail.js';

function setup() {
  const tenant = ref('test tenant'), token = ref('jwt'), jobs = ref([{ jobId:'a' }, { jobId:'b' }]);
  const calls = [];
  const detail = useJobDetail(tenant, token, jobs, (url, options) =>
    new Promise(resolve => calls.push({ url, options, resolve })));
  return { tenant, token, jobs, calls, ...detail };
}

test('latest selection wins and lease status updates in list', async () => {
  const d = setup();
  const first = d.showDetail('a'), second = d.showDetail('b');
  assert.equal(d.calls[1].url, '/api/v1/tenants/test%20tenant/jobs/b');
  assert.equal(d.calls[1].options.headers.Authorization, 'Bearer jwt');
  d.calls[1].resolve(Response.json({ jobId:'b', leaseExpired:true }));
  await second;
  d.calls[0].resolve(new Response(null, { status:404 }));
  await first;
  assert.equal(d.jobs.value[1].leaseExpired, true);
  assert.equal(d.error.value, '');
  assert.equal(d.selected.value, 'b');
});

for (const field of ['tenant','token','jobs']) {
  test('discard pending detail on change to ' + field, async () => {
    const d = setup(), original = d.jobs.value;
    const pending = d.showDetail('a');
    d[field].value = field === 'jobs' ? null : '';
    d.calls[0].resolve(Response.json({ jobId:'a', state:'leased' }));
    await pending;
    assert.equal(d.selected.value, null);
    assert.equal(original[0].state, undefined);
    assert.equal(d.loading.value, false);
  });
}

test('404 allows retry', async () => {
  const d = setup();
  const pending = d.showDetail('a');
  d.calls[0].resolve(new Response(null, { status:404 }));
  await pending;
  assert.equal(d.error.value, 'HTTP 404');
  assert.equal(d.loading.value, false);
  const retry = d.showDetail('a');
  d.calls[1].resolve(Response.json({ jobId:'a', state:'queued' }));
  await retry;
  assert.equal(d.error.value, '');
  assert.equal(d.jobs.value[0].state, 'queued');
});
