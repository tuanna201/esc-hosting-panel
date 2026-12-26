import test from 'node:test';
import assert from 'node:assert/strict';
import { validSchedule, parseCron, toCron, describeSchedule, emptyForm, formFromTask, scheduleFromForm, formError, bodyFromForm, validTarget, validEmail, statusLabel, exitMessage, syncLabel, taskError } from '../src/scheduleHelpers.js';

test('schedule rules match the server: weekly and monthly only when the manager is on', () => {
 assert.ok(validSchedule('interval', '5') && validSchedule('interval', '1440') && !validSchedule('interval', '4') && !validSchedule('interval', '1441') && !validSchedule('interval', '5.5'));
 assert.ok(validSchedule('hourly', '0') && validSchedule('hourly', '59') && !validSchedule('hourly', '60'));
 assert.ok(validSchedule('daily', '00:00') && validSchedule('daily', '23:59') && !validSchedule('daily', '24:00') && !validSchedule('daily', '7:00'));
 assert.ok(!validSchedule('weekly', '1 03:00') && validSchedule('weekly', '1 03:00', true) && validSchedule('weekly', '0 03:00', true) && !validSchedule('weekly', '7 03:00', true));
 assert.ok(validSchedule('monthly', '1 03:00', true) && validSchedule('monthly', '28 23:59', true) && !validSchedule('monthly', '29 03:00', true) && !validSchedule('monthly', '0 03:00', true));
 assert.ok(!validSchedule('weird', '1') && !validSchedule('daily', '') && !validSchedule('daily', 'x'.repeat(65)));
});
test('cron expressions map onto what the Agent can register', () => {
 assert.deepEqual(parseCron('*/15 * * * *'), { kind: 'interval', value: '15' });
 assert.deepEqual(parseCron('0 */2 * * *'), { kind: 'interval', value: '120' });
 assert.deepEqual(parseCron('30 * * * *'), { kind: 'hourly', value: '30' });
 assert.deepEqual(parseCron('5 3 * * *'), { kind: 'daily', value: '03:05' });
 assert.deepEqual(parseCron('0 4 * * 1', true), { kind: 'weekly', value: '1 04:00' });
 assert.deepEqual(parseCron('0 4 * * 7', true), { kind: 'weekly', value: '0 04:00' });
 assert.deepEqual(parseCron('0 4 15 * *', true), { kind: 'monthly', value: '15 04:00' });
 assert.equal(parseCron('0 4 * * 1').error, 'extended');
 assert.equal(parseCron('* * * * *').error, 'unsupported'); // every minute is below the 5-minute floor
 assert.equal(parseCron('*/2 * * * *').error, 'unsupported');
 assert.equal(parseCron('0 4 31 * *', true).error, 'unsupported');
 assert.equal(parseCron('0 4 * 6 *').error, 'unsupported');
 assert.equal(parseCron('0 4 *').error, 'fields');
 assert.equal(parseCron('').error, 'fields');
 assert.equal(parseCron('0 4 1,2 * *', true).error, 'unsupported');
});
test('cron round trip for every supported schedule', () => {
 for (const [k, v] of [['interval', '15'], ['interval', '120'], ['hourly', '7'], ['daily', '03:05'], ['weekly', '2 21:30'], ['monthly', '9 00:00']]) {
  const c = toCron(k, v); assert.deepEqual(parseCron(c, true), { kind: k, value: v }, c);
 }
 assert.equal(toCron('daily', '03:05'), '5 3 * * *');
});
test('descriptions exist in both languages', () => {
 for (const [k, v] of [['interval', '15'], ['interval', '60'], ['hourly', '5'], ['daily', '03:00'], ['weekly', '1 03:00'], ['monthly', '3 03:00']]) {
  assert.notEqual(describeSchedule(k, v, 'vi'), describeSchedule(k, v, 'en'));
 }
 assert.match(describeSchedule('weekly', '1 03:00', 'vi'), /Thứ hai/);
});
test('form <-> task conversion and validation', () => {
 const f = emptyForm(); f.name = 'Cron WP'; f.actionValue = '/wp-cron.php'; f.mode = 'minutes'; f.minutes = 10;
 assert.equal(formError(f, false, 'en'), '');
 assert.deepEqual(bodyFromForm(f), { name: 'Cron WP', actionKind: 'httpGet', actionValue: '/wp-cron.php', scheduleKind: 'interval', scheduleValue: '10', enabled: true, notifyOnFailure: false, notifyEmail: null });
 f.minutes = 4; assert.match(formError(f, false, 'en'), /5 minutes/);
 f.mode = 'weekly'; f.minutes = 10; assert.match(formError(f, false, 'vi'), /chưa được bật/); assert.equal(formError(f, true, 'vi'), '');
 f.mode = 'cron'; f.cron = '1 2 3'; assert.match(formError(f, true, 'en'), /5 fields/);
 f.cron = '*/3 * * * *'; assert.match(formError(f, true, 'en'), /not supported/);
 f.mode = 'daily'; f.notifyOnFailure = true; f.notifyEmail = 'bad'; assert.match(formError(f, true, 'en'), /e-mail/);
 f.notifyEmail = 'ops@example.com'; assert.equal(formError(f, true, 'en'), ''); assert.equal(bodyFromForm(f, true).notifyEmail, 'ops@example.com');
 const back = formFromTask({ name: 'A', actionKind: 'phpScript', actionValue: 'a/b.php', scheduleKind: 'weekly', scheduleValue: '3 05:15', enabled: false, notifyOnFailure: true, notifyEmail: 'x@y.vn' });
 assert.equal(back.mode, 'weekly'); assert.equal(back.weekday, 3); assert.equal(back.time, '05:15'); assert.equal(back.enabled, false); assert.equal(back.cron, '15 5 * * 3');
 assert.deepEqual(scheduleFromForm(back, true), { kind: 'weekly', value: '3 05:15' });
});
test('targets: HTTP path or relative PHP file only', () => {
 assert.ok(validTarget('httpGet', '/') && validTarget('httpGet', '/a/b-c_d.php'));
 for (const bad of ['a', '/a b', '/a?x=1', 'http://x', '/a%20']) assert.ok(!validTarget('httpGet', bad), bad);
 assert.ok(validTarget('phpScript', 'cron.php') && validTarget('phpScript', 'a/b/c.PHP'));
 for (const bad of ['/etc/x.php', '..\\x.php', 'a/../b.php', 'c:/x.php', 'a.txt', 'a//b.php', '']) assert.ok(!validTarget('phpScript', bad), bad);
 assert.ok(validEmail('a@b.vn') && !validEmail('a@b') && !validEmail('a b@c.vn') && !validEmail('<a>@b.vn'));
});
test('labels', () => {
 assert.equal(statusLabel('success', 'vi'), 'Thành công'); assert.equal(statusLabel(null, 'en'), 'Not run yet');
 assert.match(exitMessage(22, 'en'), /HTTP/); assert.match(exitMessage(999, 'vi'), /999/); assert.equal(exitMessage(0, 'vi'), '');
 for (const s of ['none', 'queued', 'leased', 'succeeded', 'needsAttention']) assert.notEqual(syncLabel(s, 'vi'), syncLabel(s, 'en'));
 for (const s of [400, 403, 404, 409, 0]) assert.ok(taskError(s, 'vi').length > 10 && taskError(s, 'en').length > 10);
});
