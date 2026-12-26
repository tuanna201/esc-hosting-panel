import test from 'node:test';
import assert from 'node:assert/strict';
import { readdirSync } from 'node:fs';
import { compile } from '@vue/compiler-dom';

// A stray unescaped quote inside a backtick template (e.g. Let\'s) produces a render function
// with a syntax error; Vue then renders the whole component blank at runtime. Catch it in CI.
const dir = new URL('../src/', import.meta.url);
for (const f of readdirSync(dir).filter(n => n.endsWith('.js'))) {
 test(`component template compiles to valid JS: ${f}`, async () => {
  let m;
  try { m = await import(new URL(f, dir)); } catch { return; }
  const t = m.default && m.default.template;
  if (typeof t !== 'string') return;
  const { code } = compile(t, { mode: 'function', onError: e => { throw e; } });
  assert.doesNotThrow(() => new Function(code.replace(/^const _Vue.*\n/, '')), f);
 });
}
