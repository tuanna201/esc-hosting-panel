/* Reload regression: sign in, reload (as a phone and as a desktop browser) and stay signed in.
   Mocked /api with a server-side session table so expiry/revocation are honoured.
   Run from src/Web after `npm run build`: node tests/session-reload.cjs */
const { chromium, devices }=require('playwright');
const { spawn }=require('node:child_process');
const port=18796;
const server=spawn('python3',['-m','http.server',String(port),'--bind','127.0.0.1','--directory','dist'],{stdio:'ignore'});
const url='http://127.0.0.1:'+port;
let failures=0;
const check=(ok,msg)=>{ if(!ok){failures++;console.log('FAIL',msg);} else console.log('ok  ',msg); };

function installApi(page,state){
 return page.route('**/api/**',route=>{
  const req=route.request(), path=new URL(req.url()).pathname, auth=(req.headers().authorization||'').replace('Bearer ','');
  const live=state.sessions.has(auth);
  const json=(body,status=200)=>route.fulfill({status,json:body});
  state.log.push(req.method()+' '+path);
  if(path.endsWith('/health')||path.endsWith('/auth/config')) return json({status:'ok',signInOnly:false,deviceTrustDays:14});
  if(path.endsWith('/auth/login')){ const t='tok-'+(++state.n)+'-'.padEnd(30,'x'); state.sessions.add(t); return json({accessToken:t,expiresIn:1800,expiresUtc:new Date(Date.now()+1800e3).toISOString(),maxExpiresUtc:new Date(Date.now()+12*3600e3).toISOString(),canExtend:true}); }
  if(path.endsWith('/auth/session/extend')) return live?json({expiresIn:1800,expiresUtc:new Date(Date.now()+1800e3).toISOString(),maxExpiresUtc:new Date(Date.now()+12*3600e3).toISOString(),canExtend:true}):route.fulfill({status:401,body:''});
  if(path.endsWith('/auth/me')) return live?json({id:'demo-user',role:'Customer',tenants:['t1'],signInOnly:false}):route.fulfill({status:401,body:''});
  if(path.endsWith('/auth/device/resume')) return route.fulfill({status:401,body:''});
  if(path.endsWith('/auth/logout')){ state.sessions.delete(auth); return route.fulfill({status:204,body:''}); }
  return live?json([]):route.fulfill({status:401,body:''});
 });
}
const signedIn=p=>p.locator('.panel-sidebar').getByText('demo',{exact:false}).count().then(()=>p.locator('button.language',{hasText:'Customer'}).count()).then(n=>n>0);
const loginVisible=p=>p.locator('input[autocomplete=current-password]').isVisible();

async function scenario(browser,name,contextOptions){
 const ctx=await browser.newContext(contextOptions); const page=await ctx.newPage();
 const state={sessions:new Set(),n:0,log:[]}; await installApi(page,state);
 await page.goto(url); await page.getByText('API ok',{exact:false}).waitFor();
 await page.locator('input[autocomplete=username]').fill('demo'); await page.locator('input[autocomplete=current-password]').fill('mock');
 await page.locator('form button').first().click(); await page.locator('button.language',{hasText:'Customer'}).waitFor();
 check(await signedIn(page),name+': signed in');
 await page.reload(); await page.waitForTimeout(800);
 check(await signedIn(page)&&!(await loginVisible(page)),name+': still signed in after reload');
 check(state.log.filter(l=>l==='POST /api/v1/auth/login').length===1,name+': password sent only once');
 await page.reload(); await page.waitForTimeout(500);
 check(await signedIn(page),name+': still signed in after a second reload');
 // the server ends the session (idle timeout / revoke): the reload must show the sign-in form, not a half-signed-in page
 state.sessions.clear(); await page.reload(); await page.waitForTimeout(800);
 check(await loginVisible(page)&&!(await signedIn(page)),name+': dead session -> sign-in form');
 check(await page.evaluate(()=>sessionStorage.getItem('esc.session'))===null,name+': dead token forgotten');
 // sign out forgets the token
 await page.locator('input[autocomplete=username]').fill('demo'); await page.locator('input[autocomplete=current-password]').fill('mock');
 await page.locator('form button').first().click(); await page.locator('button.language',{hasText:'Customer'}).waitFor();
 await page.locator('button.language',{hasText:/Đăng xuất|Sign out/}).first().click(); await page.waitForTimeout(400);
 check(await page.evaluate(()=>sessionStorage.getItem('esc.session'))===null,name+': sign out clears storage');
 await page.reload(); await page.waitForTimeout(500);
 check(await loginVisible(page),name+': after sign out a reload shows sign-in');
 check(await page.evaluate(()=>localStorage.getItem('esc.session'))===null,name+': token never in localStorage');
 await ctx.close();
}
(async()=>{
 let browser;
 try{
  for(let i=0;i<50;i++){try{if((await fetch(url)).ok)break;}catch{}await new Promise(r=>setTimeout(r,100));}
  browser=await chromium.launch({executablePath:process.env.CHROMIUM_PATH||undefined,args:['--no-sandbox']});
  await scenario(browser,'desktop',{viewport:{width:1280,height:800}});
  await scenario(browser,'Android Chrome',{...devices['Pixel 7']});
  await scenario(browser,'iPhone Safari UA',{...devices['iPhone 13'],defaultBrowserType:undefined});
 }finally{await browser?.close();server.kill();}
 console.log(failures?failures+' failures':'session reload check passed');
 process.exit(failures?1:0);
})().catch(e=>{console.error(e);server.kill();process.exit(2);});
