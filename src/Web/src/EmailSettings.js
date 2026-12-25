import {ref,onMounted} from 'vue';

// Admin page "Cài đặt email (SMTP)". The stored password is never sent back: only passwordSet is known.
export default {
 props: ['lang','token'],
 setup(props){
  const t=(vi,en)=>props.lang==='vi'?vi:en;
  const loading=ref(true), busy=ref(false), error=ref(''), notice=ref(''), info=ref(null);
  const host=ref(''), port=ref(587), tlsMode=ref('starttls'), username=ref(''), password=ref(''), clearPassword=ref(false), fromAddress=ref(''), fromName=ref('ESC Hosting Panel'), testTo=ref('');
  const headers=()=>({'Content-Type':'application/json',Authorization:'Bearer '+props.token});
  const CODES={invalid_host:['Máy chủ SMTP không hợp lệ.','Invalid SMTP host.'],invalid_port:['Cổng phải từ 1 đến 65535.','Port must be 1–65535.'],invalid_tls:['Chế độ mã hóa không hợp lệ, hoặc đang gửi mật khẩu qua kết nối không mã hóa.','Invalid TLS mode, or a password would be sent without encryption.'],invalid_from:['Địa chỉ gửi không hợp lệ.','Invalid sender address.'],invalid_fromName:['Tên người gửi không hợp lệ.','Invalid sender name.'],invalid_username:['Tên đăng nhập SMTP không hợp lệ.','Invalid SMTP username.'],invalid_password:['Mật khẩu SMTP không hợp lệ.','Invalid SMTP password.'],no_settings_key:['Máy chủ chưa có khóa mã hóa (ESC_PANEL_MFA_KEY hoặc ESC_PANEL_SETTINGS_KEY) nên không lưu được mật khẩu.','The server has no encryption key (ESC_PANEL_MFA_KEY or ESC_PANEL_SETTINGS_KEY), so the password cannot be stored.'],not_configured:['Chưa cấu hình SMTP.','SMTP is not configured.'],invalid_to:['Địa chỉ nhận không hợp lệ.','Invalid recipient address.'],send_failed:['Gửi thử thất bại. Kiểm tra máy chủ, cổng, mã hóa và thông tin đăng nhập.','The test failed. Check host, port, TLS and credentials.']};
  const explain=(status,body)=>CODES[body?.code]?t(...CODES[body.code]):status===429?t('Quá nhiều lần thử. Vui lòng chờ một phút.','Too many attempts. Please wait a minute.'):t('Không thực hiện được. Vui lòng thử lại.','The action failed. Please try again.');
  async function load(){
   loading.value=true;error.value='';
   try{
    const r=await fetch('/api/v1/admin/settings/email',{headers:headers(),cache:'no-store'});
    if(!r.ok)throw Error();
    info.value=await r.json();
    const s=info.value.settings;
    if(s){host.value=s.host;port.value=s.port;tlsMode.value=s.tlsMode;username.value=s.username||'';fromAddress.value=s.fromAddress;fromName.value=s.fromName||'';}
   }catch{error.value=t('Không tải được cài đặt.','Could not load the settings.');}
   finally{loading.value=false;}
  }
  async function save(){
   if(busy.value)return;
   busy.value=true;error.value='';notice.value='';
   try{
    const body={host:host.value,port:Number(port.value),tlsMode:tlsMode.value,username:username.value||null,fromAddress:fromAddress.value,fromName:fromName.value||null,password:clearPassword.value?'':(password.value||null)};
    const r=await fetch('/api/v1/admin/settings/email',{method:'PUT',headers:headers(),cache:'no-store',body:JSON.stringify(body)});
    if(r.status!==204){error.value=explain(r.status,await r.json().catch(()=>null));return;}
    password.value='';clearPassword.value=false;notice.value=t('Đã lưu cài đặt email.','Email settings saved.');await load();
   }catch{error.value=explain(0,null);}
   finally{busy.value=false;}
  }
  async function test(){
   if(busy.value)return;
   busy.value=true;error.value='';notice.value='';
   try{
    const r=await fetch('/api/v1/admin/settings/email/test',{method:'POST',headers:headers(),cache:'no-store',body:JSON.stringify({to:testTo.value})});
    if(r.ok)notice.value=t('Đã gửi email thử tới ','Test email sent to ')+testTo.value+'.';
    else error.value=explain(r.status,await r.json().catch(()=>null));
   }catch{error.value=explain(0,null);}
   finally{busy.value=false;}
  }
  const sourceText=()=>{const s=info.value?.source;return s==='env'?t('Biến môi trường ESC_PANEL_SMTP_* (ghi đè cài đặt dưới đây)','Environment variables ESC_PANEL_SMTP_* (override the form below)'):s==='db'?t('Cài đặt lưu trong cơ sở dữ liệu','Settings stored in the database'):s==='alert'?t('Cấu hình SMTP của Trung tâm cảnh báo','Alert Center SMTP configuration'):s==='env_invalid'?t('Biến môi trường SMTP không hợp lệ','Invalid SMTP environment variables'):t('Chưa cấu hình','Not configured');};
  onMounted(load);
  return {t,loading,busy,error,notice,info,host,port,tlsMode,username,password,clearPassword,fromAddress,fromName,testTo,save,test,sourceText};
 },
 template:`<section data-page="email-settings"><h2>{{t('Cài đặt email (SMTP)','Email (SMTP) settings')}}</h2>
  <p class="notice">{{t('Dùng để gửi liên kết đặt lại mật khẩu. Mật khẩu SMTP được mã hóa khi lưu và không bao giờ hiển thị lại.','Used to send password reset links. The SMTP password is encrypted at rest and is never shown again.')}}</p>
  <p v-if="info" role="status" data-field="mail-source">{{t('Nguồn đang dùng','Active source')}}: <strong>{{sourceText()}}</strong><template v-if="!info.linkHost"> · <span role="alert">{{t('Thiếu ESC_PANEL_SIGNIN_HTTPS_HOST nên chưa tạo được liên kết đặt lại.','ESC_PANEL_SIGNIN_HTTPS_HOST is missing, so reset links cannot be built.')}}</span></template><template v-else> · {{t('Địa chỉ liên kết','Link host')}}: <code>{{info.linkHost}}</code></template></p>
  <p v-if="info && !info.canStorePassword" class="notice" role="alert">{{t('Máy chủ chưa có khóa mã hóa nên không lưu được mật khẩu SMTP trong cơ sở dữ liệu. Đặt ESC_PANEL_SETTINGS_KEY hoặc dùng ESC_PANEL_SMTP_PASSWORD.','The server has no encryption key, so the SMTP password cannot be stored. Set ESC_PANEL_SETTINGS_KEY or use ESC_PANEL_SMTP_PASSWORD.')}}</p>
  <form @submit.prevent="save"><fieldset :disabled="busy||loading"><div class="fields">
   <label>{{t('Máy chủ SMTP','SMTP host')}}<input v-model.trim="host" required maxlength="255" placeholder="smtp.example.com" data-field="smtp-host"></label>
   <label>{{t('Cổng','Port')}}<input type="number" v-model="port" min="1" max="65535" required data-field="smtp-port"></label>
   <label>{{t('Mã hóa','Encryption')}}<select v-model="tlsMode" data-field="smtp-tls"><option value="starttls">STARTTLS (587)</option><option value="none">{{t('Không mã hóa (chỉ relay nội bộ, không đăng nhập)','None (internal relay only, no login)')}}</option></select></label>
   <label>{{t('Tên đăng nhập SMTP','SMTP username')}}<input v-model.trim="username" autocomplete="off" maxlength="255" data-field="smtp-user"></label>
   <label>{{t('Mật khẩu SMTP','SMTP password')}}<input type="password" v-model="password" autocomplete="new-password" maxlength="512" :placeholder="info?.settings?.passwordSet?t('Đã lưu — để trống để giữ nguyên','Saved — leave empty to keep'):''" data-field="smtp-password"></label>
   <label v-if="info?.settings?.passwordSet"><input type="checkbox" v-model="clearPassword"> {{t('Xóa mật khẩu đã lưu','Remove the stored password')}}</label>
   <label>{{t('Email người gửi','From address')}}<input type="email" v-model.trim="fromAddress" required maxlength="254" placeholder="noreply@esc.vn" data-field="smtp-from"></label>
   <label>{{t('Tên người gửi','From name')}}<input v-model.trim="fromName" maxlength="100"></label>
  </div>
  <p v-if="error" role="alert">{{error}}</p><p v-if="notice" role="status">{{notice}}</p>
  <button type="submit">{{t('Lưu cài đặt','Save settings')}}</button></fieldset></form>
  <h3>{{t('Gửi email thử','Send a test email')}}</h3>
  <form @submit.prevent="test"><fieldset :disabled="busy||loading||!info?.configured"><label>{{t('Gửi tới','Send to')}}<input type="email" v-model.trim="testTo" required data-field="smtp-test-to"></label><button type="submit">{{t('Gửi thử','Send test')}}</button></fieldset></form>
 </section>`
};
