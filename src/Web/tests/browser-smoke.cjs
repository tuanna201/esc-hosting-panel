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
  let pending=0,required=false;const now=new Date().toISOString(), future=new Date(Date.now()+60*86400000).toISOString();
  await p.route('**/api/**',async route=>{
   const req=route.request(), path=new URL(req.url()).pathname;requests.push([req.method(),path]);let data=[];
   const logPage=text=>Buffer.from(JSON.stringify({name:'u_ex261225.log',size:text.length,start:0,end:text.length,hasOlder:false,hasNewer:false,text})).toString('base64');
   if(path.endsWith('/logs')&&req.method()==='POST'){
    const body=req.postDataJSON();
    pending=body.name?'read':'list';
    return route.fulfill({status:202,json:{operationId:'log-'+pending}});
   }
   else if(/\/logs\/log-(list|read)$/.test(path))return route.fulfill({json:{state:'succeeded',errorCode:null,contentBase64:path.endsWith('log-list')?Buffer.from(JSON.stringify([{name:'u_ex261225.log',size:2048,modifiedUtc:now}])).toString('base64'):logPage('#Fields: date time cs-method\n2026-12-25 10:00:00 GET\n')}});
   else if(path==='/api/v1/health')data={status:'ok',browserMfaMinutes:10,deviceTrustDays:30,version:'1.1.0',mfaRequired:required,signInOnly:false};
   else if(path.endsWith('/auth/login'))data={accessToken:'lab-mock-token'};
   else if(path.endsWith('/auth/me'))data={id:'demo',role:'Admin',tenants:['demo'],signInOnly:false};
   else if(path.endsWith('/website-servers'))data=[{serverId:'win2016-lab',enabled:true}];
   else if(path.endsWith('/subscriptions'))data=[{subscriptionId:'sub1',planCode:'Basic',displayName:'Demo',status:'active'}];
   else if(path.endsWith('/usage'))data={planName:'Basic',websiteCount:2,diskBytes:61,diskQuotaMb:100,bandwidthMonthBytes:1206,bandwidthQuotaMbMonth:500,measuredUtc:now};
   else if(path.endsWith('/files')&&req.method()==='POST'){
    assert.equal(req.postDataJSON().kind,'list');
    assert.equal(req.postDataJSON().relativePath,'.');
    pending=1;
    return route.fulfill({status:202,json:{operationId:'listing'}});
   }
   else if(path.endsWith('/files'))data=[{operationId:'listing',kind:'list',state:pending-- > 0?'queued':'succeeded',relativePath:'.',createdUtc:now}];
   else if(path.endsWith('/listing/result'))data={contentBase64:Buffer.from(JSON.stringify(['assets','images','scripts'].map(name=>({name,type:'directory'})))).toString('base64')};
   else if(path.endsWith('/websites'))data=[{siteId:'site-1',siteName:'Demo site',hostname:'demo.invalid',state:'ready',jobState:'succeeded',serverId:'win2016-lab',port:80},{siteId:'site-2',siteName:'Second site',hostname:'second.invalid',state:'ready',jobState:'succeeded',serverId:'win2016-lab',port:80}];
   else if(path==='/api/v1/backup/features')data={manage:true};
   else if(path==='/api/v1/admin/backups/overview')data={websites:4,websitesWithRecentReady:3,websitesWithSchedule:2,failedLast24Hours:1,byState:[{state:'ready',count:5,sizeBytes:5242880}],byServer:[{serverId:'win2016-lab',count:5,sizeBytes:5242880}],recent:[{backupId:'b-admin-1',siteId:'site-1',tenantId:'demo',siteName:'Demo site',hostname:'demo.invalid',serverId:'win2016-lab',scope:'full',origin:'pre-restore',state:'ready',createdUtc:now,retentionUntilUtc:future,totalSizeBytes:1048576,storageProvider:'local'}]};
   else if(path==='/api/v1/admin/backup-schedule')data={schedule:{scope:'full',cadence:'daily',dayOfWeek:null,timeUtc:'02:00',retentionDays:7,enabled:false,inheritedWebsites:0},manage:true};
   else if(path.endsWith('/backups'))data=path.includes('site-2')?[]:[{backupId:'backup-1',createdUtc:now,retentionUntilUtc:future,state:'ready',manifestSha256:'a'.repeat(64)}];
   else if(path.endsWith('/ssl'))data={policy:{mode:'automatic'},orders:[{hostname:'demo.invalid',state:'issued',notAfterUtc:future}]};
   else if(path.endsWith('/alerts'))data=[{alertId:'one',serverId:'win2016-lab',reasonCodes:'cpu',emailState:'pending'},{alertId:'two',serverId:'other',acknowledgedUtc:now,reasonCodes:'disk',emailState:'sent'}];
   else if(path.endsWith('/fleet'))data=[{serverId:'win2016-lab',receivedUtc:now,reservedSites:0,health:{eligible:true,reasons:[]},snapshot:{processes:[{pid:12,name:'w3wp-fixture',workingSetBytes:1048576,cpuSeconds:2}],network:{receivedBytes:1024,sentBytes:2048,interfaceCount:1},host:{machineName:'lab',cpuPercent:18,memory:{availableBytes:4,totalBytes:8},disks:[]},services:[]}}];
   else if(path.endsWith('/server-services'))data={controlEnabled:false,services:[{name:'W3SVC',display:'World Wide Web Publishing (IIS)',start:true,stop:false,restart:true},{name:'WAS',display:'Windows Process Activation',start:false,stop:false,restart:false}]};
   else if(path.endsWith('/service-commands'))data=[];
   else if(path.endsWith('/history'))data=Array.from({length:96},(_,i)=>({receivedUtc:new Date(Date.now()-(95-i)*900000-1000).toISOString(),snapshot:{services:[],host:{disks:[],cpuPercent:i===95?18:Math.round(25+12*Math.sin(i/5)+i*13%17)}}}));
   else if(path.endsWith('/auth/logout'))return route.fulfill({status:204,body:''});
   return route.fulfill({json:data});
  });
  await p.goto('http://127.0.0.1:'+port);
  await p.getByText('API ok',{exact:false}).waitFor();
  assert.equal(await p.locator('input[autocomplete="one-time-code"]').count(),0);
  await p.getByText('Dùng mã xác thực (nếu đã đăng ký MFA)').click();
  assert.equal(await p.locator('input[autocomplete="one-time-code"]').count(),1);
  assert.equal(await p.getByText(/Ghi nhớ thiết bị này/).count(),1);
  await p.getByText('Dùng mã xác thực (nếu đã đăng ký MFA)').click();
  await p.locator('input[autocomplete=username]').fill('demo');
  await p.locator('input[autocomplete=current-password]').fill('mock');
  await p.locator('form button').first().click();
  await p.getByText('Tình trạng hosting',{exact:true}).waitFor();
  await p.waitForFunction(()=>document.querySelector('.dashboard-resources select')?.value==='win2016-lab');
  await p.getByText('Ready · có manifest',{exact:true}).waitFor();
  await p.getByText('Chưa có backup ready còn hạn',{exact:true}).waitFor();
  await p.getByText('second.invalid',{exact:true}).waitFor();
  await p.locator('.cpu-series button').click();
  await p.locator('.cpu-bars [title="18%"]').first().waitFor();
  await p.locator('.nav-label').first().click();
  assert.equal(await p.locator('.nav-label').first().getAttribute('aria-expanded'),'false');
  await p.locator('.nav-label').first().click();
  await p.locator('.site-shortcuts').nth(1).getByText('Backup',{exact:true}).click();
  await p.waitForFunction(()=>Array.from(document.querySelectorAll('select')).some(x=>x.value==='site-2'));
  // Backup Manager: admin overview, default schedule, origin column, delete gated behind its own confirmation.
  await p.locator('[data-role=backup-admin]').waitFor();
  await p.getByText('Backup lỗi 24 giờ qua',{exact:true}).waitFor();
  await p.locator('[data-role=backup-admin]').getByText('Bản an toàn trước khôi phục',{exact:true}).waitFor();
  assert.equal(await p.locator('[data-role=manage-off]').count(),0);
  await p.locator('[data-role=subscription-backup]').waitFor();
  const backupSection=p.locator('[data-role=backup-admin]').locator('xpath=ancestor::section[1]');
  await backupSection.locator('label',{hasText:/^Website/}).locator('select').selectOption('site-1');
  await backupSection.locator('td',{hasText:'Thủ công'}).first().waitFor();
  const deleteButtons=backupSection.locator('[data-action=delete-backup]');
  assert.equal(await deleteButtons.count(),1);
  assert.equal(await deleteButtons.first().isDisabled(),true);
  await backupSection.getByRole('button',{name:'Chi tiết'}).first().click();
  await p.locator('[data-role=safety-note]').waitFor();
  assert.equal(await deleteButtons.first().isDisabled(),true);
  await backupSection.locator('label',{hasText:'xác nhận xóa bản sao lưu'}).locator('input').check();
  assert.equal(await deleteButtons.first().isDisabled(),false);
  await deleteButtons.first().click();
  assert.ok(requests.some(([m,u])=>m==='POST'&&u.endsWith('/backups/backup-1/delete')),'delete request was not sent');
  await p.getByRole('button',{name:'Mở cảnh báo'}).click();
  await p.locator('tr').filter({hasText:'other'}).waitFor();
  await p.locator('select').last().selectOption('unread');
  assert.equal(await p.locator('tbody tr').count(),1);
  await p.locator('select').first().selectOption('other');
  assert.equal(await p.locator('tbody tr').count(),0);
  await p.locator('nav').getByText('Danh sách tiến trình').click();
  await p.getByText('w3wp-fixture',{exact:true}).waitFor();
  const filter=p.locator('section input[type=search]');
  await filter.fill('missing');
  assert.equal(await p.getByText('w3wp-fixture',{exact:true}).count(),0);
  await filter.fill('12');
  await p.getByText('w3wp-fixture',{exact:true}).waitFor();
  await p.locator('.nav-search input').fill('website');
  await p.locator('.nav-results button').first().click();
  await p.waitForFunction(()=>[...document.querySelectorAll('select')].some(x=>x.value==='win2016-lab'));
  const cards=p.locator('.domain-card');
  await cards.nth(1).waitFor();
  await p.locator('.site-filter input[type=search]').fill('second');
  assert.equal(await cards.count(),1);
  const tool=id=>cards.first().locator('[data-tool="'+id+'"]').click();
  await tool('ssl');
  await p.locator('.ssl-page').getByText('automatic',{exact:true}).first().waitFor();
  await p.locator('.nav-search input').fill('website');
  await p.locator('.nav-results button').first().click();
  await cards.first().waitFor();
  await tool('stats');
  await cards.getByText('61 B / 100 MB').waitFor();
  await cards.getByText('1206 B / 500 MB').waitFor();
  assert.equal(await cards.locator('select').inputValue(),'sub1');
  assert.equal(await cards.locator('[data-tool=dns],[data-tool=mail],[data-tool=wp]').count(),0);
  // Customer "Thống kê & Nhật ký": the Logs tab lists and reads the website's IIS log through the API.
  await p.locator('.nav-search input').fill('Nhật ký');
  await p.locator('.nav-results').getByText('Thống kê & Nhật ký',{exact:true}).click();
  await p.locator('[data-tab=logs]').click();
  await p.locator('[data-field=log-site]').selectOption('site-1');
  await p.locator('[data-action=load-logs]').click();
  await p.locator('[data-action=open-log]').click();
  await p.locator('[data-role=logs-text]').getByText('2026-12-25 10:00:00 GET',{exact:false}).waitFor();
  assert.equal(await p.getByText(/chưa khả dụng/).count(),0);
  assert(requests.some(([m,path])=>m==='POST'&&path.endsWith('/site-1/logs')));
  await p.locator('.nav-search input').fill('Website');
  await p.locator('.nav-results').getByText('Website & Tên miền').click();
  await cards.nth(1).waitFor();
  await tool('files');
  await p.locator('.file-manager').getByText('assets').first().waitFor();
  await p.locator('section select').filter({has:p.locator('option[value="site-1"]')}).first().selectOption('site-1');
  await p.waitForTimeout(2150);
  assert(requests.some(([,path])=>path.endsWith('/files/listing/result')));
  await p.locator('.nav-search input').fill('Website');
  await p.locator('.nav-results').getByText('Website & Tên miền').click();
  await cards.nth(1).waitFor();
  assert(requests.some(([m,path])=>m==='GET'&&path.endsWith('/websites')));
  for(const width of [1440,768,390,320]){
   await p.setViewportSize({width,height:850});
   assert(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1),'overflow at '+width);
  }
  await p.setViewportSize({width:1440,height:900});
  await p.getByRole('button',{name:'Quản lý máy chủ',exact:true}).first().click();
  await p.getByText('Thời gian hoạt động',{exact:true}).waitFor();
  await p.getByRole('tab',{name:'Dịch vụ',exact:true}).click();
  await p.getByText(/Điều khiển dịch vụ đang tắt/).waitFor();
  assert.equal(await p.getByRole('button',{name:'Khởi động lại'}).count(),0,'no control buttons while control is off');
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
  assert.deepEqual(requests.filter(([m])=>m!=='GET').map(x=>x[1]),['/api/v1/auth/login','/api/v1/tenants/demo/websites/site-1/backups/backup-1/delete','/api/v1/tenants/demo/websites/site-1/logs','/api/v1/tenants/demo/websites/site-1/logs','/api/v1/tenants/demo/websites/site-1/files','/api/v1/auth/logout']);
  required=true;await p.reload();await p.getByText('API ok',{exact:false}).waitFor();
  assert.equal(await p.locator('input[autocomplete="one-time-code"][required]').count(),1);
  assert.deepEqual(errors,[]);
  console.log('Mock browser smoke passed: optional/required MFA, dashboard, SSL and backup metadata, search, automatic GETs, sole server, monitoring, all menu pages at 4 widths, logout.');
 }finally{await browser?.close();server.kill();}
})().catch(e=>{console.error(e);process.exitCode=1;});
