import {ref,computed} from 'vue';

// Admin: issue a temporary password or e-mail a reset link for one account. The temporary password is shown once.
export default {
 props: ['lang','token','target','mfaDisabled'],
 emits: ['close','done'],
 setup(props,{emit}){
  const t=(vi,en)=>props.lang==='vi'?vi:en;
  const code=ref(''), adminPassword=ref(''), enable=ref(true), busy=ref(false), error=ref(''), issued=ref(''), notice=ref('');
  const valid=computed(()=>props.mfaDisabled?adminPassword.value.length>0:/^\d{6}$/.test(code.value));
  const headers=()=>({'Content-Type':'application/json',Authorization:'Bearer '+props.token});
  const base=()=>'/api/v1/admin/accounts/'+encodeURIComponent(props.target.accountId);
  function failure(status,body){
   if(status===403&&(body?.code==='mfa_required'||body?.code==='password_required'))return props.mfaDisabled?t('Mật khẩu quản trị không đúng.','Your administrator password is wrong.'):t('Mã xác thực không đúng hoặc đã dùng. Hãy đợi mã mới.','The code is wrong or already used. Wait for the next one.');
   if(status===429)return t('Quá nhiều lần thử. Vui lòng chờ một phút.','Too many attempts. Please wait a minute.');
   if(status===409)return t('Không thể cấp mật khẩu cho chính bạn.','You cannot issue a password for your own account.');
   return t('Không thực hiện được. Vui lòng thử lại.','The action failed. Please try again.');
  }
  async function issue(){
   if(busy.value||!valid.value)return;
   busy.value=true;error.value='';
   try{
    const r=await fetch(base()+'/temporary-password',{method:'POST',cache:'no-store',headers:headers(),body:JSON.stringify({totpCode:props.mfaDisabled?null:code.value,adminPassword:props.mfaDisabled?adminPassword.value:null,enableAccount:enable.value})});
    const b=await r.json().catch(()=>null);
    if(!r.ok){error.value=failure(r.status,b);return;}
    issued.value=b.temporaryPassword;emit('done');
   }catch{error.value=failure(0,null);}
   finally{busy.value=false;code.value='';adminPassword.value='';}
  }
  async function sendEmail(){
   if(busy.value)return;
   busy.value=true;error.value='';notice.value='';
   try{
    const r=await fetch(base()+'/reset-email',{method:'POST',cache:'no-store',headers:headers()});
    if(r.status===204)notice.value=t('Đã gửi email đặt mật khẩu tới địa chỉ liên hệ của tài khoản.','The password email was sent to the account’s contact address.');
    else if(r.status===409)error.value=t('Chưa gửi được: tài khoản phải đang hoạt động và có email liên hệ, và Cài đặt email (SMTP) phải được cấu hình.','Not sent: the account must be enabled and have a contact email, and Email (SMTP) settings must be configured.');
    else error.value=failure(r.status,null);
   }catch{error.value=failure(0,null);}
   finally{busy.value=false;}
  }
  async function copy(){try{await navigator.clipboard.writeText(issued.value);notice.value=t('Đã sao chép.','Copied.');}catch{}}
  return {t,code,adminPassword,enable,busy,error,issued,notice,valid,issue,sendEmail,copy,emit};
 },
 template:`<div class="plesk-drawer-backdrop" data-dialog="temp-password" @click.self="emit('close')"><div class="plesk-drawer onboarding-step" role="dialog" aria-labelledby="temp-pw-title" @keydown.esc="emit('close')">
  <h3 id="temp-pw-title">{{t('Mật khẩu của','Password for')}} {{target.username}}</h3>
  <template v-if="!issued">
   <ul class="login-as-rules">
    <li>{{t('Tạo mật khẩu tạm ngẫu nhiên; chủ tài khoản phải đổi ở lần đăng nhập đầu.','Creates a random temporary password; the owner must change it at the next sign-in.')}}</li>
    <li>{{t('Mọi phiên đăng nhập và thiết bị tin cậy của tài khoản bị thu hồi. Việc này được ghi nhật ký.','All sessions and remembered devices of the account are revoked. The action is logged.')}}</li>
   </ul>
   <form @submit.prevent="issue"><fieldset :disabled="busy">
    <label v-if="!mfaDisabled">{{t('Mã xác thực 6 số của bạn (xác nhận lại)','Your 6-digit authenticator code (confirm again)')}}<input v-model.trim="code" inputmode="numeric" autocomplete="one-time-code" maxlength="6" pattern="[0-9]{6}" required data-field="temp-code"></label>
    <template v-else><p class="notice">{{t('MFA đang tắt nên không có mã xác thực. Nhập mật khẩu quản trị của bạn để xác nhận.','MFA is switched off, so there is no authenticator code. Enter your administrator password to confirm.')}}</p>
    <label>{{t('Mật khẩu quản trị của bạn','Your administrator password')}}<input type="password" v-model="adminPassword" autocomplete="current-password" required data-field="temp-admin-password"></label></template>
    <label><input type="checkbox" v-model="enable"> {{t('Đồng thời bật tài khoản nếu đang bị khóa (ví dụ tài khoản import từ Plesk)','Also enable the account if it is disabled (for example imported from Plesk)')}}</label>
    <p v-if="error" role="alert">{{error}}</p><p v-if="notice" role="status">{{notice}}</p>
    <button type="submit" :disabled="!valid">{{t('Tạo mật khẩu tạm','Issue temporary password')}}</button>
    <button type="button" @click="sendEmail">{{t('Gửi email đặt mật khẩu','Send password email')}}</button>
    <button type="button" @click="emit('close')">{{t('Đóng','Close')}}</button>
   </fieldset></form>
  </template>
  <template v-else>
   <p class="notice" role="status">{{t('Mật khẩu tạm chỉ hiển thị một lần. Hãy gửi cho chủ tài khoản qua kênh an toàn.','The temporary password is shown only once. Send it to the owner through a secure channel.')}}</p>
   <p><code data-field="temp-issued">{{issued}}</code></p>
   <button type="button" @click="copy">{{t('Sao chép','Copy')}}</button><button type="button" @click="issued='';emit('close')">{{t('Đã lưu, đóng','Saved, close')}}</button>
   <p v-if="notice" role="status">{{notice}}</p>
  </template>
 </div></div>`
};
