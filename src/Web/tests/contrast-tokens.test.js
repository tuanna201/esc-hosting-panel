import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
// Guards the shared colour tokens (WCAG AA) so a palette tweak cannot silently make text unreadable again.
const css=readFileSync(new URL('../src/style.css',import.meta.url),'utf8');
const lum=h=>{const n=parseInt(h.slice(1),16);return [n>>16&255,n>>8&255,n&255].map(v=>{v/=255;return v<=.03928?v/12.92:((v+.055)/1.055)**2.4}).reduce((a,v,i)=>a+v*[.2126,.7152,.0722][i],0)};
const ratio=(a,b)=>{const [x,y]=[lum(a),lum(b)].sort((p,q)=>q-p);return (x+.05)/(y+.05)};
const token=(block,name)=>{const m=[...block.matchAll(new RegExp('--'+name+':\\s*(#[0-9a-fA-F]{6})','g'))];return m.at(-1)?.[1]};
const rootLight=css.slice(css.indexOf('/* ---- Contrast pass'));
const darkStart=rootLight.indexOf('@media (prefers-color-scheme: dark)');
const lightBlock=rootLight.slice(0,darkStart), darkBlock=rootLight.slice(darkStart);
const pairs=[
 ['light muted on white',token(lightBlock,'muted'),'#ffffff'],
 ['light muted on canvas',token(lightBlock,'muted'),'#fafbfc'],
 ['light link on white',token(lightBlock,'link'),'#ffffff'],
 ['light disabled text',token(lightBlock,'disabled-text'),token(lightBlock,'disabled-bg')],
 ['sidebar text on sidebar',token(lightBlock,'sidebar-text'),'#384958'],
 ['sidebar muted on sidebar',token(lightBlock,'sidebar-muted'),'#384958'],
 ['sidebar muted on group header',token(lightBlock,'sidebar-muted'),'#2b3946'],
 ['sidebar text on hover',token(lightBlock,'sidebar-text'),'#2a3b4a'],
 ['sidebar text on active','#ffffff','#526b7d'],
 ['dark text on surface',token(darkBlock,'text'),'#192b3e'],
 ['dark muted on surface',token(darkBlock,'muted'),'#192b3e'],
 ['dark muted on canvas',token(darkBlock,'muted'),'#102032'],
 ['dark link on surface',token(darkBlock,'link'),'#192b3e'],
 ['dark link on canvas',token(darkBlock,'link'),'#102032'],
 ['dark disabled text',token(darkBlock,'disabled-text'),token(darkBlock,'disabled-bg')],
];
for(const [name,fg,bg] of pairs)test('contrast >= 4.5: '+name,()=>{assert.ok(fg&&bg,'token missing for '+name);const r=ratio(fg,bg);assert.ok(r>=4.5,`${name}: ${fg} on ${bg} = ${r.toFixed(2)}`);});
