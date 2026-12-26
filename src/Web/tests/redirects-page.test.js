import test from 'node:test';
import assert from 'node:assert/strict';
import {filterRules,ruleProblem,defaultStatus} from '../src/RedirectsPage.js';
import Page from '../src/RedirectsPage.js';

const rules=[{ruleId:'1',kind:'redirect',sourcePath:'/old',targetValue:'https://x.vn/new',statusCode:301},{ruleId:'2',kind:'errorPage',sourcePath:'/',targetValue:'404.html',statusCode:404}];
test('rules are split by tab and searched by path or target',()=>{
 assert.deepEqual(filterRules(rules,'redirect','').map(r=>r.ruleId),['1']);
 assert.deepEqual(filterRules(rules,'errorPage','404').map(r=>r.ruleId),['2']);
 assert.deepEqual(filterRules(rules,'redirect','zzz'),[]);
 assert.equal(filterRules(rules,'','').length,2);
});
test('default status follows the rule kind',()=>{assert.equal(defaultStatus('redirect'),301);assert.equal(defaultStatus('errorPage'),404);});
test('client check mirrors the old form constraints and leaves the rest to the server',()=>{
 assert.equal(ruleProblem('redirect','/a','https://b',301,'en'),'');
 assert.equal(ruleProblem('errorPage','/','404.html',503,'en'),'');
 assert.ok(ruleProblem('redirect','a','x',301,'en'));
 assert.ok(ruleProblem('redirect','/a','',301,'en'));
 assert.ok(ruleProblem('redirect','/a','x',404,'vi'));
 assert.ok(ruleProblem('errorPage','/','x',301,'vi'));
});
test('page lists, adds and never offers delete or edit actions',()=>{
 assert.ok(Page.template.includes('data-role="rule-form"')&&Page.template.includes('data-tab="errorPage"'));
 assert.ok(!/delete|xóa/i.test(Page.template));
});
