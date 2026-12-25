/* Computed-style contrast audit (WCAG AA) over the built panel.
   Run from src/Web after `npm run build`: node tests/contrast-audit.cjs
   Visits every menu page in light/dark x desktop/mobile with mocked /api calls and
   fails when visible text is below 4.5:1 (3:1 for large text). Needs Playwright + Chromium. */
const { chromium }=require('playwright');
const { spawn }=require('node:child_process');
const port=18793;
const server=spawn('python3',['-m','http.server',String(port),'--bind','127.0.0.1','--directory','dist'],{stdio:'ignore'});
const now=new Date().toISOString();
function mock(path,method){
 if(path==='/api/v1/health')return {status:'ok',browserMfaMinutes:10,version:'1.1.0',mfaRequired:false,signInOnly:false};
 if(path.endsWith('/auth/login'))return {accessToken:'mock'};
 if(path.endsWith('/auth/me'))return {id:'demo',role:'Admin',tenants:['demo'],signInOnly:false};
 if(path.endsWith('/website-servers'))return [{serverId:'win-lab',enabled:true}];
 if(path.endsWith('/auth/logout'))return null;
 if(path.endsWith('/admin/customers'))return [1,2,3].map(i=>({accountId:'a'+i,customerName:'Khách hàng '+i,username:'user'+i,tenantId:'t'+i,enabled:i!==2,createdUtc:now,subscriptionNames:'Basic, Pro',hostnames:'example'+i+'.vn',serverIds:'win-lab'}));
 if(path.endsWith('/admin/resellers'))return [1,2].map(i=>({accountId:'r'+i,customerName:'Đại lý '+i,username:'dl'+i,tenantId:'rt'+i,enabled:true,createdUtc:now,customerCount:i,subscriptionCount:i,websiteCount:i,planName:'Reseller'}));
 if(path.endsWith('/admin/domains'))return [1,2].map(i=>({domain:'ten-mien-dai-'+i+'.example.vn',hostname:'ten-mien-dai-'+i+'.example.vn',siteId:'s'+i,customerName:'Khách hàng '+i,serverId:'win-lab',state:'ready',enabled:true}));
 if(path.endsWith('/admin/subscriptions'))return [1,2].map(i=>({subscriptionId:'sub'+i,planCode:'Basic',planName:'Basic',displayName:'Thuê bao '+i,status:'active',customerName:'Khách hàng '+i,tenantId:'t'+i,createdUtc:now}));
 if(path.endsWith('/admin/service-plans'))return [{planId:'p1',code:'Basic',name:'Basic',displayName:'Basic',diskQuotaMb:1000,bandwidthQuotaMbMonth:5000}];
 return [];
}
const AUDIT=()=>{
 const parse=c=>{const m=c.match(/rgba?\(([^)]+)\)/);if(!m)return null;const p=m[1].split(/[ ,\/]+/).filter(Boolean).map(Number);return {r:p[0],g:p[1],b:p[2],a:p.length>3?p[3]:1};};
 const blend=(f,b)=>({r:f.r*f.a+b.r*(1-f.a),g:f.g*f.a+b.g*(1-f.a),b:f.b*f.a+b.b*(1-f.a),a:1});
 const lum=c=>{const l=v=>{v/=255;return v<=.03928?v/12.92:Math.pow((v+.055)/1.055,2.4)};return .2126*l(c.r)+.7152*l(c.g)+.0722*l(c.b)};
 const canvas=getComputedStyle(document.documentElement).colorScheme.includes('dark')?{r:16,g:32,b:50,a:1}:{r:255,g:255,b:255,a:1};
 const bgOf=el=>{const chain=[];for(let e=el;e;e=e.parentElement){const s=getComputedStyle(e);const c=parse(s.backgroundColor);if(c&&c.a>0)chain.push(c);if(c&&c.a===1)break;}
  let bg=chain.length&&chain[chain.length-1].a===1?chain.pop():parseBody();for(;chain.length;)bg=blend(chain.pop(),bg);return bg;};
 const parseBody=()=>{const c=parse(getComputedStyle(document.body).backgroundColor);return c&&c.a===1?c:canvas;};
 const out=[];const seen=new Set();
 for(const el of document.querySelectorAll('body *')){
  if(!el.offsetParent&&getComputedStyle(el).position!=='fixed')continue;
  const text=[...el.childNodes].filter(n=>n.nodeType===3&&n.textContent.trim()).map(n=>n.textContent.trim()).join(' ');
  if(!text)continue;
  const s=getComputedStyle(el);if(s.visibility==='hidden')continue;
  const r=el.getBoundingClientRect();if(!r.width||!r.height)continue;
  let op=1;for(let e=el;e;e=e.parentElement)op*=parseFloat(getComputedStyle(e).opacity);
  let fg=parse(s.color);if(!fg)continue;fg={...fg,a:fg.a*op};
  const bg=bgOf(el);const f=blend(fg,bg);
  const L1=lum(f),L2=lum(bg);const ratio=(Math.max(L1,L2)+.05)/(Math.min(L1,L2)+.05);
  const size=parseFloat(s.fontSize),bold=parseInt(s.fontWeight)>=700;const large=size>=24||(size>=18.66&&bold);
  const need=large?3:4.5;
  if(ratio<need){const key=el.tagName+'.'+el.className+'|'+s.color+'|'+text.slice(0,20);if(seen.has(key))continue;seen.add(key);
   out.push({ratio:+ratio.toFixed(2),need,el:el.tagName.toLowerCase()+(el.className&&typeof el.className==='string'?'.'+el.className.split(' ').join('.'):''),text:text.slice(0,40),fg:s.color,bg:`rgb(${bg.r|0},${bg.g|0},${bg.b|0})`});}
 }
 return out;
};
(async()=>{
 let browser,failures=0;
 try{
  for(let i=0;i<50;i++){try{if((await fetch('http://127.0.0.1:'+port)).ok)break;}catch{}await new Promise(r=>setTimeout(r,100));}
  browser=await chromium.launch({executablePath:process.env.CHROMIUM_PATH||undefined,args:['--no-sandbox']});
  for(const scheme of ['light','dark'])for(const width of [1280,390]){
   const ctx=await browser.newContext({viewport:{width,height:900},colorScheme:scheme});
   const p=await ctx.newPage();
   await p.route('**/api/**',r=>{const m=mock(new URL(r.request().url()).pathname,r.request().method());return m===null?r.fulfill({status:204,body:''}):r.fulfill({json:m});});
   await p.goto('http://127.0.0.1:'+port);await p.getByText('API ok',{exact:false}).waitFor();
   const report=async label=>{const f=await p.evaluate(AUDIT);for(const x of f){failures++;console.log(`[${scheme} ${width}] ${label}: ${x.ratio}:${x.need} ${x.el} "${x.text}" fg=${x.fg} bg=${x.bg}`);}};
   await report('login');
   await p.locator('input[autocomplete=username]').fill('demo');
   await p.locator('input[autocomplete=current-password]').fill('mock');
   await p.locator('form button').first().click();
   await p.locator('.panel-sidebar').waitFor({state:'attached'});await p.waitForTimeout(400);
   const open=async()=>{if(width<=700&&!(await p.locator('.panel-sidebar.open').count()))await p.locator('.menu-toggle').click();};
   await open();await report('menu');
   const n=await p.locator('.panel-sidebar nav button').count();
   for(let i=0;i<n;i++){await open();const b=p.locator('.panel-sidebar nav button').nth(i);const name=(await b.textContent()).trim().slice(0,24);
    if(await b.isDisabled())continue;await b.click();await p.mouse.move(width-3,3);await p.waitForTimeout(250);await report('page '+name);}
   await ctx.close();
  }
 }finally{await browser?.close();server.kill();}
 console.log(failures?`${failures} contrast failures`:'contrast audit passed');
 process.exit(failures?1:0);
})().catch(e=>{console.error(e);server.kill();process.exit(2);});
