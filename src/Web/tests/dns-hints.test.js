import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

test('DNS hints component only reads and never sends a write request', () => {
 const src = readFileSync(new URL('../src/DnsHints.js', import.meta.url), 'utf8');
 assert.doesNotMatch(src, /method:\s*['"](POST|PUT|DELETE|PATCH)/);
 assert.match(src, /dns-hints/);
 assert.match(src, /không sửa DNS/);
});
