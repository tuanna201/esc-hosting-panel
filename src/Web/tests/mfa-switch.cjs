/* Optional local browser test for the temporary MFA switch (ESC_PANEL_MFA_DISABLED).
   Run from src/Web after `npm run build`: node tests/mfa-switch.cjs
   No real API: every /api call is intercepted. Checks the sign-in page, the account page, the admin notice and
   the locked "log in as" buttons with the switch on, and that nothing changes with it off. */
const { chromium }=require('playwright');
const { spawn }=require('node:child_process');
const assert=require('node:assert/strict');
const port=18792;
const server=spawn('python3',['-m','http.server',String(port),'--bind','127.0.0.1','--directory','dist'],{stdio:'ignore'});
async function scenario(browser,mfaDisabled){
 const p=await browser.newPage({viewport:{width:1440,height:900}});
 const errors=[],logins=[];p.on('pageerror',e=>errors.push(e.message));
 await p.route('**/api/**',async route=>{
  const req=route.request(),path=new URL(req.url()).pathname;let data=[];
  if(path==='/api/v1/health')data={status:'ok',deviceTrustDays:30,version:'1.1.0',mfaRequired:!mfaDisabled,mfaDisabled,signInOnly:false};
  else if(path.endsWith('/auth/login')){logins.push(req.postDataJSON());data={accessToken:'mock-token',expiresIn:1800};}
  else if(path.endsWith('/auth/me'))data={id:'admin-1',role:'Admin',tenants:[],signInOnly:false,mfaDisabled};
  else if(path.endsWith('/auth/devices'))data=[];
  else if(path.endsWith('/auth/logout'))return route.fulfill({status:204,body:''});
  return route.fulfill({json:data});
 });
 await p.goto('http://127.0.0.1:'+port);
 await p.getByText('API ok',{exact:false}).waitFor();
 const codeBox=p.locator('input[autocomplete="one-time-code"]');
 await p.locator('input[autocomplete=username]').fill('boss');
 await p.locator('input[autocomplete=current-password]').fill('mock-password');
 if(mfaDisabled){
  assert.equal(await codeBox.count(),0,'code box shown while MFA is off');
  assert.equal(await p.getByText(/mã xác thực|authenticator code|Dùng mã khôi phục|recovery code/i).count(),0,'MFA wording on the sign-in form');
  assert.equal(await p.getByText(/Ghi nhớ thiết bị này/).count(),0,'remember-device option shown');
 }else assert.equal(await p.locator('input[autocomplete="one-time-code"]').count(),1,'code box missing while MFA is on');
 if(!mfaDisabled){await p.locator('input[autocomplete="one-time-code"]').fill('123456');}
 await p.locator('form button').first().click();
 await p.getByText(/boss · Admin/).waitFor();
 assert.equal(logins.length,1);
 if(mfaDisabled){
  assert.equal(logins[0].totpCode,null);assert.equal(logins[0].recoveryCode,null);assert.equal(logins[0].rememberBrowser,false);
  await p.locator('[data-role=mfa-off]').waitFor();
  assert.match(await p.locator('[data-role=mfa-off]').innerText(),/MFA tạm tắt/);
 }else{
  assert.equal(logins[0].totpCode,'123456');
  assert.equal(await p.locator('[data-role=mfa-off]').count(),0,'notice shown while MFA is on');
 }
 await p.getByRole('button',{name:/boss · Admin/}).click();
 await p.getByText(/Phiên đăng nhập đã xác thực|Session|Phiên/).first().waitFor();
 assert.equal(await p.getByRole('heading',{name:/Xác thực hai yếu tố|Two-factor authentication/}).count(),mfaDisabled?0:1,'MFA enrolment section visibility');
 assert.equal(await p.getByRole('button',{name:/Đăng ký MFA|Enroll MFA/}).count(),mfaDisabled?0:1);
 assert.deepEqual(errors,[]);
 await p.close();
}
(async()=>{
 let browser;
 try{
  for(let i=0;i<50;i++){try{if((await fetch('http://127.0.0.1:'+port)).ok)break;}catch{}await new Promise(r=>setTimeout(r,100));}
  browser=await chromium.launch({executablePath:process.env.CHROMIUM_PATH||undefined,args:['--no-sandbox']});
  await scenario(browser,true);
  await scenario(browser,false);
  console.log('PASS MFA switch browser test');
 }finally{if(browser)await browser.close();server.kill();}
})().catch(e=>{console.error(e);process.exit(1);});
