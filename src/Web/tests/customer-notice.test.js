import test from 'node:test';
import assert from 'node:assert/strict';
import { noticeError, noticeReady, noticeResultText } from '../src/customerNotice.js';

const support = { enabled: true, mailConfigured: true, mfaRequired: true };
const base = { subject: 'Bảo trì', body: 'Nội dung', audience: { recipients: 3, tooMany: false }, confirmed: '3', mfaRequired: true, code: '123456', support };
test('sending needs the flag, mail settings, text, the exact typed count and a code with MFA', () => {
 assert.equal(noticeReady(base), true);
 assert.equal(noticeReady({ ...base, support: { ...support, enabled: false } }), false);
 assert.equal(noticeReady({ ...base, support: { ...support, mailConfigured: false } }), false);
 assert.equal(noticeReady({ ...base, subject: '  ' }), false);
 assert.equal(noticeReady({ ...base, body: '' }), false);
 assert.equal(noticeReady({ ...base, body: 'x'.repeat(5001) }), false);
 assert.equal(noticeReady({ ...base, confirmed: '2' }), false);
 assert.equal(noticeReady({ ...base, confirmed: '' }), false);
 assert.equal(noticeReady({ ...base, audience: { recipients: 0, tooMany: false }, confirmed: '0' }), false);
 assert.equal(noticeReady({ ...base, audience: { recipients: 3, tooMany: true } }), false);
 assert.equal(noticeReady({ ...base, code: '12' }), false);
 assert.equal(noticeReady({ ...base, mfaRequired: false, code: '' }), true);
});
test('errors and result text exist in both languages', () => {
 for (const [s, c] of [[403, 'mfa_required'], [403, ''], [429, ''], [400, ''], [409, 'notice_disabled'], [409, 'not_configured'], [409, 'too_many'], [409, 'no_recipients'], [409, 'count_changed'], [409, ''], [500, '']])
  for (const vi of [true, false]) assert.ok(noticeError(s, c, vi).length > 8);
 assert.equal(noticeResultText({ sent: 2, failed: 1 }, false), 'Sent 2 e-mails, 1 failed.');
 assert.match(noticeResultText({ sent: 2, failed: 1 }, true), /2 email/);
 assert.equal(noticeResultText(null, true), '');
});
