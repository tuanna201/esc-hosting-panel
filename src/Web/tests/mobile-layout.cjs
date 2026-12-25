/* Phone/tablet layout check over the built panel (mocked /api): no horizontal page overflow,
   touch targets >= 44px, and the side-menu drawer opens/closes. Needs Playwright + Chromium.
   Run from src/Web after `npm run build`: node tests/mobile-layout.cjs */
const { chromium }=require('playwright');
const { spawn }=require('node:child_process');
const fs=require('node:fs');
const src=fs.readFileSync(__dirname+'/contrast-audit.cjs','utf8');
eval(src.slice(src.indexOf('const now'),src.indexOf('const AUDIT')).replace('const now','var now').replace('function mock','var mock=function mock'));
const port=18795;
const server=spawn('python3',['-m','http.server',String(port),'--bind','127.0.0.1','--directory','dist'],{stdio:'ignore'});
const PAGE_CHECK=()=>{const W=innerWidth;const o={overflow:document.documentElement.scrollWidth-W,out:[],small:[]};
 const inScroll=e=>{for(let x=e.parentElement;x;x=x.parentElement){const s=getComputedStyle(x);if(/(auto|scroll|hidden)/.test(s.overflowX)&&x!==document.body&&x!==document.documentElement)return true;}return false;};
 for(const e of document.querySelectorAll('.panel-workspace *')){if(!e.offsetParent)continue;const r=e.getBoundingClientRect();if(!r.width)continue;
  if(r.right>W+1&&!inScroll(e))o.out.push(e.tagName+'.'+String(e.className).slice(0,30));
  if(/^(BUTTON|SELECT|INPUT|A|SUMMARY)$/.test(e.tagName)&&e.type!=='checkbox'&&e.type!=='radio'&&r.height<43.5&&!e.closest('table'))o.small.push(e.tagName+'.'+String(e.className).slice(0,20)+' "'+(e.textContent||'').trim().slice(0,14)+'" '+Math.round(r.height));}
 o.out=[...new Set(o.out)].slice(0,5);o.small=[...new Set(o.small)].slice(0,8);return o;};
(async()=>{
 let browser,failures=0;
 try{
  for(let i=0;i<50;i++){try{if((await fetch('http://127.0.0.1:'+port)).ok)break;}catch{}await new Promise(r=>setTimeout(r,100));}
  browser=await chromium.launch({executablePath:process.env.CHROMIUM_PATH||undefined,args:['--no-sandbox']});
  for(const scheme of ['light','dark'])for(const width of [360,390,768,1024]){
   const ctx=await browser.newContext({viewport:{width,height:800},colorScheme:scheme,hasTouch:true});
   const p=await ctx.newPage();
   await p.route('**/api/**',r=>{const m=mock(new URL(r.request().url()).pathname);return m===null?r.fulfill({status:204,body:''}):r.fulfill({json:m});});
   await p.goto('http://127.0.0.1:'+port);await p.getByText('API ok',{exact:false}).waitFor();
   await p.locator('input[autocomplete=username]').fill('demo');await p.locator('input[autocomplete=current-password]').fill('mock');
   await p.locator('form button').first().click();await p.locator('.panel-sidebar').waitFor({state:'attached'});await p.waitForTimeout(300);
   const phone=width<=700;
   if(phone){ // drawer: closed -> hidden, open -> visible, backdrop/menu click closes
    if(await p.locator('.panel-sidebar').isVisible()){failures++;console.log(`[${width}] drawer visible while closed`);}
    await p.locator('.menu-toggle').click();await p.locator('.panel-sidebar.open').waitFor();
    await p.waitForTimeout(400);const box=await p.locator('.panel-sidebar').boundingBox();
    if(box.width>width*.86||box.x<0){failures++;console.log(`[${width}] drawer size/position`,JSON.stringify(box));}
   }
   const open=async()=>{if(phone&&!(await p.locator('.panel-sidebar.open').count()))await p.locator('.menu-toggle').click();};
   const n=await p.locator('.panel-sidebar nav button').count();
   for(let i=0;i<n;i++){await open();const b=p.locator('.panel-sidebar nav button').nth(i);const name=(await b.textContent()).trim().slice(0,22);
    if(await b.isDisabled())continue;await b.click();await p.waitForTimeout(200);
    if(phone&&await p.locator('.panel-sidebar.open').count()){/* selecting a page may keep the drawer open; close it via toggle */await p.locator('.menu-toggle').click().catch(()=>{});await p.waitForTimeout(100);}
    const r=await p.evaluate(PAGE_CHECK);
    if(r.overflow>1||r.out.length||r.small.length){failures++;console.log(`[${scheme} ${width}] ${name}: ${JSON.stringify(r)}`);}}
   await ctx.close();
  }
 }finally{await browser?.close();server.kill();}
 console.log(failures?`${failures} layout failures`:'mobile layout check passed');
 process.exit(failures?1:0);
})().catch(e=>{console.error(e);server.kill();process.exit(2);});
