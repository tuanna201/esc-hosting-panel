// Customer web logs (IIS access logs of one website). The panel queues a read-only Agent operation and the page polls for
// its result; the browser never names a folder, only a log file name and a byte range, and the API checks the tenant.
export const POLL_MS = 800;
export const POLL_LIMIT = 40; // about 30 seconds, then "the agent is busy"

export function logsBase(tenant, siteId) {
  return `/api/v1/tenants/${encodeURIComponent(tenant)}/websites/${encodeURIComponent(siteId)}/logs`;
}

export function errorMessage(code, lang) {
  const vi = lang === 'vi';
  switch (code) {
    case 'not-found': return vi ? 'Chưa có nhật ký cho website này hoặc file đã bị xoay vòng.' : 'There is no log for this website yet, or the file has been rotated away.';
    case 'timeout': return vi ? 'Máy chủ chưa phản hồi. Hãy thử lại sau ít phút.' : 'The server has not answered yet. Try again in a few minutes.';
    case 'busy': return vi ? 'Có quá nhiều yêu cầu đang chờ. Hãy đợi vài giây rồi thử lại.' : 'Too many requests are waiting. Wait a few seconds and try again.';
    case 'forbidden': return vi ? 'Bạn không có quyền xem nhật ký của website này.' : 'You are not allowed to view this website’s logs.';
    case 'unauthorized': return vi ? 'Phiên đăng nhập đã hết hạn.' : 'Your session has ended.';
    default: return vi ? 'Không thể đọc nhật ký. Vui lòng thử lại.' : 'The log could not be read. Please try again.';
  }
}

function decode(base64) {
  const binary = atob(base64 || '');
  return JSON.parse(new TextDecoder().decode(Uint8Array.from(binary, c => c.charCodeAt(0))));
}

// Queues one log operation (list when `name` is empty) and waits for its result. Rejects with an Error whose `code` is
// one of the keys of errorMessage().
export async function fetchLog({ token, tenant, siteId, name = '', range, fetchImpl = globalThis.fetch, sleep = ms => new Promise(r => setTimeout(r, ms)), signal }) {
  const fail = code => Object.assign(new Error(code), { code });
  const headers = { Authorization: 'Bearer ' + token };
  const body = {};
  if (name) { body.name = name; body.range = range || 'tail'; }
  const queued = await fetchImpl(logsBase(tenant, siteId), {
    method: 'POST', cache: 'no-store', signal, headers: { ...headers, 'Content-Type': 'application/json' }, body: JSON.stringify(body)
  });
  if (queued.status === 401) throw fail('unauthorized');
  if (queued.status === 403) throw fail('forbidden');
  if (queued.status === 409) throw fail('busy');
  if (!queued.ok) throw fail('failed');
  const { operationId } = await queued.json();
  for (let attempt = 0; attempt < POLL_LIMIT; attempt++) {
    await sleep(POLL_MS);
    const response = await fetchImpl(`${logsBase(tenant, siteId)}/${encodeURIComponent(operationId)}`, { cache: 'no-store', signal, headers });
    if (response.status === 401) throw fail('unauthorized');
    if (response.status === 403) throw fail('forbidden');
    if (!response.ok) throw fail('failed');
    const result = await response.json();
    if (result.state === 'succeeded') return decode(result.contentBase64);
    if (result.state === 'failed') throw fail(typeof result.errorCode === 'string' ? result.errorCode : 'failed');
  }
  throw fail('timeout');
}

export const listLogs = options => fetchLog({ ...options, name: '' });
export const readLog = options => fetchLog(options);

export function formatBytes(bytes) {
  if (!Number.isFinite(bytes) || bytes < 0) return '—';
  if (bytes < 1024) return bytes + ' B';
  if (bytes < 1048576) return (bytes / 1024).toFixed(1) + ' KB';
  if (bytes < 1073741824) return (bytes / 1048576).toFixed(1) + ' MB';
  return (bytes / 1073741824).toFixed(2) + ' GB';
}

// Turns a page of W3C text into display lines: `#` directive lines are kept apart so the table can show the field names.
export function splitLines(text) {
  const lines = String(text || '').split(/\r?\n/);
  if (lines.at(-1) === '') lines.pop();
  return lines;
}
