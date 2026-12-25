import test from 'node:test';
import assert from 'node:assert/strict';
import { uploadErrorText, bytesToBase64 } from '../src/SslUploadForm.js';

test('every validator error code has a Vietnamese and an English message', () => {
 for (const code of ['too-large', 'invalid-format', 'missing-key', 'key-mismatch', 'domain-mismatch', 'expired', 'not-yet-valid', 'weak-key', 'ca-certificate', 'wrong-usage', 'chain-untrusted', 'invalid-request', 'conflict', 'off']) {
  assert.notEqual(uploadErrorText(code, 'vi'), uploadErrorText(code, 'en'), code);
  assert.ok(uploadErrorText(code, 'vi').length > 10 && uploadErrorText(code, 'en').length > 10, code);
 }
 assert.match(uploadErrorText('???', 'en'), /Could not upload/);
});
test('error messages never echo secrets', () => {
 for (const code of ['key-mismatch', 'invalid-format']) assert.doesNotMatch(uploadErrorText(code, 'en'), /BEGIN|PRIVATE KEY -----/);
});
test('bytesToBase64 handles large buffers without overflowing the call stack', () => {
 const bytes = new Uint8Array(65536).map((_, i) => i % 251);
 assert.equal(Buffer.from(bytesToBase64(bytes), 'base64').equals(Buffer.from(bytes)), true);
});
