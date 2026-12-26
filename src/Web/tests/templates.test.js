import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {compile} from '@vue/compiler-dom';
for(const name of ['main','FleetPanel','DashboardPanel','SiteCards','ToolTiles','ToolFrame','RedirectsPage','UsagePanel','CpuHistory','FileManager']){
 test(name+' runtime template compiles',()=>{
  const source=readFileSync(new URL('../src/'+name+'.js',import.meta.url),'utf8');
  const a=source.indexOf('template:`')+10,b=source.lastIndexOf('`');
  assert(a>=10&&b>a);
  const result=compile(source.slice(a,b),{mode:'function',onError:e=>{throw e}});
  assert.equal(typeof new Function('Vue',result.code),'function');
 });
}
