import assert from 'node:assert/strict';
import { test } from 'node:test';
import Addons, { draftOf, invalidDraft, limitFields, grantFields } from '../src/Addons.js';

const valid = () => ({ ...draftOf(), addonCode: 'extra-1', displayName: 'Extra', extraWebsites: 2 });

test('a new draft adds nothing, so it is invalid until a limit or permission is set', () => {
 const d = { ...draftOf(), addonCode: 'x', displayName: 'X' };
 assert.equal(invalidDraft(d), 'empty');
 d.grantSsl = true;
 assert.equal(invalidDraft(d), '');
});
test('code, name and numeric ranges are validated', () => {
 assert.equal(invalidDraft({ ...valid(), addonCode: 'bad code' }), 'name');
 assert.equal(invalidDraft({ ...valid(), displayName: '  ' }), 'name');
 assert.equal(invalidDraft({ ...valid(), extraWebsites: -1 }), 'extraWebsites');
 assert.equal(invalidDraft({ ...valid(), extraWebsites: 1001 }), 'extraWebsites');
 assert.equal(invalidDraft({ ...valid(), extraDiskMb: 1.5 }), 'extraDiskMb');
 assert.equal(invalidDraft(valid()), '');
});
test('editing an add-on keeps its values', () => {
 const d = draftOf({ addonCode: 'a', displayName: 'A', enabled: false, limits: { extraDiskMb: 500, grantPhp: true } });
 assert.equal(d.extraDiskMb, 500); assert.equal(d.grantPhp, true); assert.equal(d.enabled, false);
 assert.equal(limitFields.length, 9); assert.equal(grantFields.length, 3);
});
test('the page never shows tenant ids and explains the off state', () => {
 const tpl = Addons.template;
 assert.ok(!/tenant/i.test(tpl));
 assert.ok(tpl.includes('data-role="addons-off"'));
 assert.ok(tpl.includes('Máy chủ chưa hỗ trợ dịch vụ bổ sung'));
 assert.ok(tpl.includes('Hạn mức hiệu lực của thuê bao'));
});
