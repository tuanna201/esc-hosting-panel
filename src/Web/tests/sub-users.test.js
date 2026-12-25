import test from 'node:test';
import assert from 'node:assert/strict';
import { LEVELS, levelLabel, subUserErrorText } from '../src/SubUsers.js';

test('levels have both languages and unknown levels fall back to the raw value', () => {
 for (const k of Object.keys(LEVELS)) assert.notEqual(levelLabel(k, 'vi'), levelLabel(k, 'en'));
 assert.equal(levelLabel('weird', 'en'), 'weird');
 assert.deepEqual(Object.keys(LEVELS).sort(), ['manager', 'readonly']);
});
test('error texts cover the API statuses in both languages', () => {
 for (const s of [400, 403, 409, 0]) { assert.ok(subUserErrorText(s, 'vi').length > 10); assert.ok(subUserErrorText(s, 'en').length > 10); }
 assert.match(subUserErrorText(409, 'en'), /limit of 10/);
 assert.doesNotMatch(subUserErrorText(400, 'en'), /undefined/);
});
