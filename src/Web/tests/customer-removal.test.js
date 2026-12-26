import test from 'node:test';
import assert from 'node:assert/strict';
import { canCancel, customerRemovalError, customerRemovalReady } from '../src/customerRemoval.js';

const on = { enabled: true, mfaRequired: true, status: null };
test('the button needs the server flag, the typed username and (with MFA) a six digit code', () => {
 assert.equal(customerRemovalReady({ username: 'kh1', info: { enabled: false }, typed: 'kh1', code: '123456' }), false);
 assert.equal(customerRemovalReady({ username: 'kh1', info: on, typed: 'kh', code: '123456' }), false);
 assert.equal(customerRemovalReady({ username: 'kh1', info: on, typed: 'kh1', code: '12' }), false);
 assert.equal(customerRemovalReady({ username: 'kh1', info: on, typed: 'kh1', code: ' 123456 ' }), true);
 assert.equal(customerRemovalReady({ username: 'kh1', info: { ...on, mfaRequired: false }, typed: 'kh1', code: '' }), true);
 assert.equal(customerRemovalReady({ username: 'kh1', info: { ...on, status: { state: 'running' } }, typed: 'kh1', code: '123456' }), false);
 assert.equal(customerRemovalReady({ username: 'kh1', info: { ...on, status: { state: 'cancelled' } }, typed: 'kh1', code: '123456' }), true);
 assert.equal(customerRemovalReady({ username: '', info: on, typed: '', code: '123456' }), false);
});
test('errors are written for every status in both languages and never mention resellers', () => {
 for (const [s, c] of [[403, 'mfa_required'], [403, ''], [429, ''], [404, ''], [400, ''], [409, 'customer_removal_disabled'], [409, 'customer_removal_alreadyRemoving'], [409, 'customer_removal_conflict'], [409, ''], [500, '']]) {
  for (const vi of [true, false]) { const text = customerRemovalError(s, c, vi); assert.ok(text.length > 8); assert.doesNotMatch(text, /đại lý|reseller/i); }
 }
});
test('cancel is offered only while the server says it is possible', () => {
 assert.equal(canCancel({ status: { canCancel: true } }), true);
 assert.equal(canCancel({ status: { canCancel: false } }), false);
 assert.equal(canCancel(null), false);
});
