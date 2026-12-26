import test from 'node:test';
import assert from 'node:assert/strict';
import { generatePassword, validPassword, validLogin, protectedDirsError, syncLabel, SYNC } from '../src/ProtectedDirs.js';

test('generated passwords are valid, long enough and different each time', () => {
 const seen = new Set();
 for (let i = 0; i < 50; i++) { const p = generatePassword(); assert.ok(validPassword(p), p); assert.equal(p.length, 20); seen.add(p); }
 assert.equal(seen.size, 50);
});
test('password and login rules match the server', () => {
 assert.ok(validPassword('Abcdefghi1') && validPassword('with space :colon'));
 for (const bad of ['short', '123456789', 'x'.repeat(129), 'tiếng việt 12345', 'tab\there12345']) assert.ok(!validPassword(bad), bad);
 assert.ok(validLogin('bob') && validLogin('a.b-c_d') && validLogin('User01'));
 for (const bad of ['ab', '-abc', 'a:b', 'a b', 'x'.repeat(33), '']) assert.ok(!validLogin(bad), bad);
});
test('error and state texts exist in both languages', () => {
 for (const s of [400, 403, 409, 501, 0]) { assert.ok(protectedDirsError(s, 'vi').length > 10 && protectedDirsError(s, 'en').length > 10); }
 assert.match(protectedDirsError(409, 'en'), /HTTPS/);
 for (const k of Object.keys(SYNC)) assert.notEqual(syncLabel(k, 'vi'), syncLabel(k, 'en'));
});
