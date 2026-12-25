import {ref} from 'vue';

// Shown instead of the panel while the account still has an administrator-issued temporary password.
export default {
 props: ['lang','token'],
 emits: ['changed','signout'],
 setup(props,{emit}){
  const t=(vi,en)=>props.lang==='vi'?vi:en;
  const current=ref(''), password=ref(''), confirm=ref(''), busy=ref(false), error=ref('');
  async function submit(){
   if(busy.value)return;
   if(password.value.length<12||password.value.trim()===''||password.value!==confirm.value||password.value===current.value){
    error.value=t('Mật khẩu mới phải có ít nhất 12 ký tự, khác mật khẩu tạm và trùng với phần xác nhận.','The new password must be at least 12 characters, differ from the temporary one and match its confirmation.');return;
   }
   busy.value=true;error.value='';
   try{
    const r=await fetch('/api/v1/auth/change-password',{method:'POST',cache:'no-store',redirect:'error',headers:{'Content-Type':'application/json',Authorization:'Bearer '+props.token},body:JSON.stringify({currentPassword:current.value,newPassword:password.value})});
    if(r.status===204){current.value=password.value=confirm.value='';emit('changed');}
    else if(r.status===429)error.value=t('Quá nhiều lần thử. Vui lòng chờ vài phút.','Too many attempts. Please wait a few minutes.');
    else error.value=t('Mật khẩu tạm không đúng hoặc mật khẩu mới không hợp lệ.','The temporary password is wrong or the new password is not valid.');
   }catch{error.value=t('Không thể xác nhận kết quả. Hãy thử lại.','Could not confirm the result. Please try again.');}
   finally{busy.value=false;}
  }
  return {t,current,password,confirm,busy,error,submit};
 },
 template:`<section class="account-panel" data-page="force-password-change"><h2>{{t('Đặt mật khẩu mới','Set a new password')}}</h2>
  <p class="notice" role="status">{{t('Quản trị viên đã cấp mật khẩu tạm cho tài khoản này. Bạn cần đặt mật khẩu mới trước khi dùng panel.','An administrator issued a temporary password for this account. Choose a new password before using the panel.')}}</p>
  <form @submit.prevent="submit"><fieldset :disabled="busy">
   <label>{{t('Mật khẩu tạm','Temporary password')}}<input type="password" v-model="current" autocomplete="current-password" required maxlength="1024" data-field="temp-current"></label>
   <label>{{t('Mật khẩu mới (ít nhất 12 ký tự)','New password (at least 12 characters)')}}<input type="password" v-model="password" autocomplete="new-password" required minlength="12" maxlength="1024" data-field="temp-new"></label>
   <label>{{t('Xác nhận mật khẩu mới','Confirm new password')}}<input type="password" v-model="confirm" autocomplete="new-password" required minlength="12" maxlength="1024"></label>
   <p v-if="error" role="alert">{{error}}</p>
   <button type="submit">{{busy?t('Đang lưu…','Saving…'):t('Lưu mật khẩu mới','Save new password')}}</button>
   <button type="button" class="forgot-link" @click="$emit('signout')">{{t('Đăng xuất','Sign out')}}</button>
  </fieldset></form></section>`
};
