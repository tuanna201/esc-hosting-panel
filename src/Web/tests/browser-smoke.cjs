/* Optional local smoke: requires built dist, Playwright and Chromium.
   Run from src/Web: node tests/browser-smoke.cjs
   No real API, credentials or writes; all /api calls intercepted. */
const { chromium }=require('playwright');
const { spawn }=require('node:child_process');
const assert=require('node:assert/strict');
const port=18791;
const server=spawn('python3',['-m','http.server',String(port),'--bind','127.0.0.1','--directory','dist'],{stdio:'ignore'});
(async()=>{
 let browser;
 try{
  for(let i=0;i<50;i++){try{if((await fetch('http://127.0.0.1:'+port)).ok)break;}catch{}await new Promise(r=>setTimeout(r,100));}
  browser=await chromium.launch({executablePath:process.env.CHROMIUM_PATH||'/usr/bin/chromium',args:['--no-sandbox']});
  const p=await browser.newPage({viewport:{width:1440,height:900}});
  const errors=[],requests=[];p.on('pageerror',e=>errors.push(e.message));
  let required=false;const now=new Date().toISOString(), future=new Date(Date.now()+60*86400000).toISOString();
  await p.route('**/api/**',async route=>{
   const req=route.request(), path=new URL(req.url()).pathname;requests.push([req.method(),path]);let data=[];
   if(path==='/api/v1/health')data={status:'ok',mfaRequired:required,signInOnly:false};
   else if(path.endsWith('/auth/login'))data={accessToken:'lab-mock-token'};
   else if(path.endsWith('/auth/me'))data={id:'demo',role:'Admin',tenants:['demo'],signInOnly:false};
   else if(path.endsWith('/website-servers'))data=[{serverId:'win2016-lab',enabled:true}];
   else if(path.endsWith('/subscriptions'))data=[];
   else if(path.endsWith('/websites'))data=[{siteId:'site-1',siteName:'Demo site',hostname:'demo.invalid',state:'ready',jobState:'succeeded',serverId:'win2016-lab',port:80},{siteId:'site-2',siteName:'Second site',hostname:'second.invalid',state:'ready',jobState:'succeeded',serverId:'win2016-lab',port:80}];
   else if(path.endsWith('/backups'))data=path.includes('site-2')?[]:[{backupId:'backup-1',createdUtc:now,retentionUntilUtc:future,state:'ready',manifestSha256:'a'.repeat(64)}];
   else if(path.endsWith('/ssl'))data={policy:{mode:'automatic'},orders:[{hostname:'demo.invalid',state:'issued',notAfterUtc:future}]};
   else if(path.endsWith('/fleet'))data=[{serverId:'win2016-lab',receivedUtc:now,reservedSites:0,health:{eligible:true,reasons:[]},snapshot:{processes:[{pid:12,name:'w3wp-fixture',workingSetBytes:1048576,cpuSeconds:2}],network:{receivedBytes:1024,sentBytes:2048,interfaceCount:1},host:{machineName:'lab',cpuPercent:18,memory:{availableBytes:4,totalBytes:8},disks:[]},services:[]}}];
   else if(path.endsWith('/history'))data=[];
   else if(path.endsWith('/auth/logout'))return route.fulfill({status:204,body:''});
   return route.fulfill({json:data});
  });
  await p.goto('http://127.0.0.1:'+port);
  await p.getByText('API ok',{exact:false}).waitFor();
  assert.equal(await p.locator('input[autocomplete="one-time-code"]').count(),0);
  await p.getByText('Dùng mã xác thực (nếu đã đăng ký MFA)').click();
  assert.equal(await p.locator('input[autocomplete="one-time-code"]').count(),1);
  await p.getByText('Dùng mã xác thực (nếu đã đăng ký MFA)').click();
  await p.locator('input[autocomplete=username]').fill('demo');
  await p.locator('input[autocomplete=current-password]').fill('mock');
  await p.locator('form button').first().click();
  await p.getByText('Tình trạng hosting',{exact:true}).waitFor();
  await p.waitForFunction(()=>document.querySelector('.dashboard-resources select')?.value==='win2016-lab');
  await p.getByText('Ready · có manifest',{exact:true}).waitFor();
  await p.getByText('Chưa có backup ready còn hạn',{exact:true}).waitFor();
  await p.getByText('second.invalid',{exact:true}).waitFor();
  await p.locator('input[type=search]').fill('website');
  await p.locator('.nav-results button').first().click();
  await p.waitForFunction(()=>[...document.querySelectorAll('select')].some(x=>x.value==='win2016-lab'));
  assert(requests.some(([m,path])=>m==='GET'&&path.endsWith('/websites')));
  for(const width of [1440,768,390,320]){
   await p.setViewportSize({width,height:850});
   assert(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1),'overflow at '+width);
  }
  await p.setViewportSize({width:1440,height:900});
  await p.getByRole('button',{name:'Giám sát',exact:true}).first().click();
  await p.getByText('Sức khỏe & năng lực máy chủ').waitFor();
  await p.waitForFunction(()=>document.body.textContent.includes('win2016-lab'));
  await p.getByText('w3wp-fixture',{exact:true}).waitFor();
  await p.getByText('RX ',{exact:false}).first().waitFor();
  await p.emulateMedia({colorScheme:'dark'});
  assert.equal(await p.evaluate(()=>getComputedStyle(document.documentElement).colorScheme),'dark');
  const menu=await p.locator('.panel-sidebar nav button').allTextContents();
  for(let i=0;i<menu.length;i++){
   await p.setViewportSize({width:1440,height:900});
   await p.locator('.panel-sidebar nav button').nth(i).click();
   await p.locator('.page-help').waitFor();
   for(const width of [1440,768,390,320]){
    await p.setViewportSize({width,height:850});
    assert(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1),'overflow '+menu[i]+' at '+width);
   }
  }
  await p.setViewportSize({width:1440,height:900});
  await p.getByRole('button',{name:'Đăng xuất',exact:true}).first().click();
  await p.locator('input[autocomplete=username]').waitFor();
  assert.deepEqual(requests.filter(([m])=>m!=='GET').map(x=>x[1]),['/api/v1/auth/login','/api/v1/auth/logout']);
  required=true;await p.reload();await p.getByText('API ok',{exact:false}).waitFor();
  assert.equal(await p.locator('input[autocomplete="one-time-code"][required]').count(),1);
  assert.deepEqual(errors,[]);
  console.log('Mock browser smoke passed: optional/required MFA, dashboard, SSL and backup metadata, search, automatic GETs, sole server, monitoring, all menu pages at 4 widths, logout.');
 }finally{await browser?.close();server.kill();}
})().catch(e=>{console.error(e);process.exitCode=1;});
