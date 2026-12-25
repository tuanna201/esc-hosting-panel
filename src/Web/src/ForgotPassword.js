import {ref} from 'vue';

// "Quên mật khẩu": the answer is the same whatever the input, so the page never says whether an account exists.
export default {
 props: ['lang','initialUsername'],
 emits: ['back','recovery'],
 setup(props){
  const t=(vi,en)=>props.lang==='vi'?vi:en;
  const identifier=ref(props.initialUsername||''), busy=ref(false), sent=ref(false), error=ref('');
  async function submit(){
   if(busy.value||!identifier.value.trim())return;
   busy.value=true;error.value='';
   try{
    const r=await fetch('/api/v1/auth/forgot-password',{method:'POST',cache:'no-store',redirect:'error',headers:{'Content-Type':'application/json'},body:JSON.stringify({identifier:identifier.value.trim()})});
    if(r.status===429)error.value=t('Quá nhiều yêu cầu. Vui lòng thử lại sau vài phút.','Too many requests. Please try again in a few minutes.');
    else if(r.ok)sent.value=true;
    else error.value=t('Không gửi được yêu cầu. Vui lòng thử lại.','The request could not be sent. Please try again.');
   }catch{error.value=t('Không gửi được yêu cầu. Vui lòng thử lại.','The request could not be sent. Please try again.');}
   finally{busy.value=false;}
  }
  return {t,identifier,busy,sent,error,submit};
 },
 template:`<form class="password-reset" @submit.prevent="submit">
  <p v-if="!sent">{{t('Nhập tên đăng nhập hoặc email của tài khoản. Chúng tôi sẽ gửi liên kết đặt lại mật khẩu nếu tài khoản tồn tại và có email.','Enter the account username or email. We will send a reset link if the account exists and has an email address.')}}</p>
  <p v-else role="status" data-field="forgot-sent">{{t('Nếu thông tin khớp một tài khoản có email, liên kết đặt lại mật khẩu đã được gửi. Liên kết có hiệu lực 45 phút và chỉ dùng một lần. Hãy kiểm tra cả thư rác.','If the details match an account with an email address, a reset link has been sent. It is valid for 45 minutes and works once. Check your spam folder too.')}}</p>
  <fieldset :disabled="busy" v-if="!sent">
   <label>{{t('Tên đăng nhập hoặc email','Username or email')}}<input v-model.trim="identifier" autocomplete="username" required maxlength="254" data-field="forgot-identifier"></label>
   <p v-if="error" role="alert">{{error}}</p>
   <button type="submit">{{busy?t('Đang gửi…','Sending…'):t('Gửi liên kết đặt lại','Send reset link')}}</button>
  </fieldset>
  <button type="button" class="forgot-link" @click="$emit('recovery')">{{t('Dùng mã khôi phục MFA thay thế','Use an MFA recovery code instead')}}</button>
  <button type="button" class="forgot-link" @click="$emit('back')">{{t('Quay lại đăng nhập','Back to sign in')}}</button>
 </form>`
};
