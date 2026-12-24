import {ref} from 'vue';

export default {
 props: ['lang','initialUsername'],
 emits: ['back','changed'],
 setup(props,{emit}){
  const t=(vi,en)=>props.lang==='vi'?vi:en;
  const user=ref(props.initialUsername||''), recovery=ref(''), otp=ref('');
  const password=ref(''), confirm=ref(''), busy=ref(false), error=ref('');
  async function reset(){
   if(busy.value)return;
   if(!password.value.trim()||password.value!==confirm.value){
    error.value=t('Kiểm tra lại mật khẩu mới và phần xác nhận.','Check the new password and its confirmation.');
    return;
   }
   busy.value=true;
   error.value='';
   try{
    const response=await fetch('/api/v1/auth/reset-password',{
     method:'POST',cache:'no-store',redirect:'error',
     headers:{'Content-Type':'application/json'},
     body:JSON.stringify({username:user.value.trim(),recoveryCode:recovery.value.trim(),totpCode:otp.value.trim(),newPassword:password.value})
    });
    if(response.status===204){
     password.value=confirm.value=recovery.value=otp.value='';
     emit('changed',user.value.trim());
    }else if(response.status===429){
     error.value=t('Quá nhiều yêu cầu. Vui lòng chờ một phút.','Too many attempts. Please wait one minute.');
    }else if(response.status===401){
     error.value=t('Không xác minh được thông tin. Kiểm tra tên đăng nhập và cả hai mã.','Check your username and both codes.');
    }else throw Error();
   }catch{
    error.value=t('Không thể xác nhận kết quả. Hãy thử đăng nhập bằng mật khẩu mới.','Could not confirm the result. Try signing in with your new password.');
   }finally{otp.value='';busy.value=false;}
  }
  return {t,user,recovery,otp,password,confirm,busy,error,reset};
 },
 template:`<form class="password-reset" @submit.prevent="reset">
  <p>{{t('Dùng một mã khôi phục đã lưu khi bật MFA và mã hiện tại từ ứng dụng xác thực. Nếu thiếu một trong hai, hãy liên hệ quản trị viên.','Use a saved MFA recovery code and the current code from your authenticator. Contact your administrator if either is unavailable.')}}</p>
  <fieldset :disabled="busy">
   <label>{{t('Tên đăng nhập','Username')}}<input v-model.trim="user" autocomplete="username" required minlength="3" maxlength="64"></label>
   <label>{{t('Mã khôi phục dùng một lần (32 ký tự)','Single-use recovery code (32 characters)')}}<input v-model.trim="recovery" type="password" autocomplete="off" required pattern="[a-fA-F0-9]{32}" maxlength="32"></label>
   <label>{{t('Mã ứng dụng xác thực (6 số)','Authenticator code (6 digits)')}}<input v-model.trim="otp" inputmode="numeric" autocomplete="one-time-code" required pattern="[0-9]{6}" maxlength="6"></label>
   <label>{{t('Mật khẩu mới (ít nhất 12 ký tự)','New password (at least 12 characters)')}}<input type="password" v-model="password" autocomplete="new-password" required minlength="12" maxlength="1024"></label>
   <label>{{t('Xác nhận mật khẩu mới','Confirm new password')}}<input type="password" v-model="confirm" autocomplete="new-password" required minlength="12" maxlength="1024"></label>
   <p>{{t('Đặt lại mật khẩu sẽ đăng xuất tất cả các phiên. MFA vẫn được bật.','Resetting signs out all sessions. MFA stays enabled.')}}</p>
   <p v-if="error" role="alert">{{error}}</p>
   <button type="submit">{{busy?t('Đang xác minh…','Verifying…'):t('Đặt lại mật khẩu','Reset password')}}</button>
   <button type="button" class="forgot-link" @click="$emit('back')">{{t('Quay lại đăng nhập','Back to sign in')}}</button>
  </fieldset>
 </form>`
};
