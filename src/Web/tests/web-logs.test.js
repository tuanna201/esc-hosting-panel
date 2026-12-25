import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { POLL_LIMIT, errorMessage, fetchLog, formatBytes, listLogs, logsBase, readLog, splitLines } from '../src/webLogs.js';
import StatsLogsPage from '../src/StatsLogsPage.js';

const b64 = value => Buffer.from(JSON.stringify(value), 'utf8').toString('base64');
const json = (status, body) => ({ ok: status >= 200 && status < 300, status, json: async () => body });
const noSleep = async () => {};

function fakeServer(results) {
  const calls = [];
  const fetchImpl = async (url, init = {}) => {
    calls.push({ url, method: init.method || 'GET', body: init.body, auth: init.headers?.Authorization });
    if (init.method === 'POST') return json(202, { operationId: 'op-1' });
    return results.shift();
  };
  return { calls, fetchImpl };
}

test('logs URL is scoped to one tenant and one website and is encoded', () => {
  assert.equal(logsBase('acme', '11111111-1111-1111-1111-111111111111'), '/api/v1/tenants/acme/websites/11111111-1111-1111-1111-111111111111/logs');
  assert.equal(logsBase('a/b', 's?x'), '/api/v1/tenants/a%2Fb/websites/s%3Fx/logs');
});

test('listing queues an empty request, then polls until the Agent has answered', async () => {
  const server = fakeServer([json(200, { state: 'queued' }), json(200, { state: 'leased' }), json(200, { state: 'succeeded', contentBase64: b64([{ name: 'u_ex261225.log', size: 10, modifiedUtc: '2026-12-25T00:00:00Z' }]) })]);
  const files = await listLogs({ token: 't', tenant: 'acme', siteId: 'site', fetchImpl: server.fetchImpl, sleep: noSleep });
  assert.equal(files[0].name, 'u_ex261225.log');
  assert.equal(server.calls[0].method, 'POST');
  assert.equal(server.calls[0].auth, 'Bearer t');
  assert.deepEqual(JSON.parse(server.calls[0].body), {});
  assert.equal(server.calls.length, 4);
  assert.match(server.calls[1].url, /\/logs\/op-1$/);
});

test('reading sends the file name and range, and defaults to the newest page', async () => {
  const page = { name: 'u_ex261225.log', size: 5, start: 0, end: 5, hasOlder: false, hasNewer: false, text: 'a\nb\n' };
  let server = fakeServer([json(200, { state: 'succeeded', contentBase64: b64(page) })]);
  assert.deepEqual(await readLog({ token: 't', tenant: 'acme', siteId: 's', name: 'u_ex261225.log', fetchImpl: server.fetchImpl, sleep: noSleep }), page);
  assert.deepEqual(JSON.parse(server.calls[0].body), { name: 'u_ex261225.log', range: 'tail' });
  server = fakeServer([json(200, { state: 'succeeded', contentBase64: b64(page) })]);
  await readLog({ token: 't', tenant: 'acme', siteId: 's', name: 'u_ex261225.log', range: 'before:99', fetchImpl: server.fetchImpl, sleep: noSleep });
  assert.equal(JSON.parse(server.calls[0].body).range, 'before:99');
});

test('non-ASCII log text survives the Base64 transport', async () => {
  const page = { text: 'GET /trang-chủ 200\n' };
  const server = fakeServer([json(200, { state: 'succeeded', contentBase64: b64(page) })]);
  assert.equal((await readLog({ token: 't', tenant: 'a', siteId: 's', name: 'u_ex261225.log', fetchImpl: server.fetchImpl, sleep: noSleep })).text, page.text);
});

test('failures map to clear codes and never hang', async () => {
  const code = async fetchImpl => fetchLog({ token: 't', tenant: 'a', siteId: 's', fetchImpl, sleep: noSleep }).then(() => 'ok', e => e.code);
  assert.equal(await code(async () => json(401, {})), 'unauthorized');
  assert.equal(await code(async () => json(403, {})), 'forbidden');
  assert.equal(await code(async () => json(409, {})), 'busy');
  assert.equal(await code(async () => json(400, {})), 'failed');
  const failed = fakeServer([json(200, { state: 'failed', errorCode: 'not-found' })]);
  assert.equal(await code(failed.fetchImpl), 'not-found');
  const never = fakeServer(Array.from({ length: POLL_LIMIT }, () => json(200, { state: 'queued' })));
  assert.equal(await code(never.fetchImpl), 'timeout');
  assert.equal(never.calls.length, 1 + POLL_LIMIT);
  const forbiddenPoll = fakeServer([json(403, {})]);
  assert.equal(await code(forbiddenPoll.fetchImpl), 'forbidden');
});

test('messages exist in both languages for every code', () => {
  for (const c of ['not-found', 'timeout', 'busy', 'forbidden', 'unauthorized', 'other'])
    for (const l of ['vi', 'en']) assert.ok(errorMessage(c, l).length > 10);
  assert.notEqual(errorMessage('busy', 'vi'), errorMessage('busy', 'en'));
});

test('helpers', () => {
  assert.equal(formatBytes(0), '0 B');
  assert.equal(formatBytes(2048), '2.0 KB');
  assert.equal(formatBytes(5 * 1048576), '5.0 MB');
  assert.equal(formatBytes(-1), '—');
  assert.deepEqual(splitLines('a\r\nb\n'), ['a', 'b']);
  assert.deepEqual(splitLines(''), []);
  assert.deepEqual(splitLines(null), []);
});

test('the Logs tab is real: site picker, file list, pager, no placeholder, no raw HTML', () => {
  const t = StatsLogsPage.template;
  assert.doesNotMatch(t, /chưa khả dụng|not available yet/);
  for (const marker of ['data-role="web-logs"', 'data-field="log-site"', 'data-action="load-logs"', 'data-action="open-log"', 'data-action="logs-older"', 'data-action="logs-newer"', 'data-action="logs-newest"', 'data-role="logs-text"'])
    assert.ok(t.includes(marker), marker);
  assert.doesNotMatch(t, /v-html/);
  const src = readFileSync(new URL('../src/webLogs.js', import.meta.url), 'utf8');
  assert.doesNotMatch(src, /localStorage|sessionStorage|document\.cookie/);
});
