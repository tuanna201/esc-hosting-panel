import {ref,onMounted} from 'vue';

// Page opened from the e-mailed link (https://panel.esc.vn/#reset=TOKEN). The token is read from the URL fragment by
// the caller, so it never reaches server logs; it is posted only to the reset API and cleared from the address bar.
export default {
 props: ['lang','token'],
 emits: ['done','back'],
 setup(props,{emit}){
  const t=(vi,en)=>props.lang==='vi'?vi:en;
  const state=ref('checking'), needsMfa=ref(false), otp=ref(''), password=ref(''), confirm=ref(''), busy=ref(false), error=ref('');
  async function post(path,body){return fetch('/api/v1/auth/reset-password/'+path,{method:'POST',cache:'no-store',redirect:'error',headers:{'Content-Type':'application/json'},body:JSON.stringify(body)});}
  onMounted(async()=>{
   try{
    const r=await post('check',{token:props.token});
    if(r.status===429){state.value='busy';return;}
    const b=r.ok?await r.json():{valid:false};
    needsMfa.value=!!b.needsMfa;state.value=b.valid?'form':'invalid';
   }catch{state.value='invalid';}
  });
  async function submit(){
   if(busy.value)return;
   if(password.value.length<12||password.value.trim()===''||password.value!==confirm.value){
    error.value=t('Mật khẩu mới phải có ít nhất 12 ký tự và trùng với phần xác nhận.','The new password must be at least 12 characters and match its confirmation.');return;
   }
   busy.value=true;error.value='';
   try{
    const r=await post('confirm',{token:props.token,totpCode:needsMfa.value?otp.value.trim():null,newPassword:password.value});
    if(r.status===204){password.value=confirm.value=otp.value='';state.value='done';emit('done');}
    else if(r.status===429)error.value=t('Quá nhiều yêu cầu. Vui lòng chờ một phút.','Too many attempts. Please wait one minute.');
    else error.value=needsMfa.value?t('Liên kết đã hết hạn hoặc mã xác thực không đúng. Nếu mã sai, hãy đợi mã mới và thử lại.','The link has expired or the authenticator code is wrong. If the code is wrong, wait for the next one and try again.'):t('Liên kết đã hết hạn hoặc đã được dùng. Hãy yêu cầu liên kết mới.','The link has expired or was already used. Request a new link.');
   }catch{error.value=t('Không thể xác nhận kết quả. Hãy thử đăng nhập bằng mật khẩu mới.','Could not confirm the result. Try signing in with your new password.');}
   finally{otp.value='';busy.value=false;}
  }
  return {t,state,needsMfa,otp,password,confirm,busy,error,submit};
 },
 template:`<div class="password-reset" data-page="reset-by-email">
  <p v-if="state==='checking'" role="status">{{t('Đang kiểm tra liên kết…','Checking the link…')}}</p>
  <p v-else-if="state==='busy'" role="alert">{{t('Quá nhiều yêu cầu. Vui lòng chờ một phút rồi mở lại liên kết.','Too many requests. Wait a minute and open the link again.')}}</p>
  <p v-else-if="state==='invalid'" role="alert" data-field="reset-invalid">{{t('Liên kết không hợp lệ, đã hết hạn hoặc đã được dùng. Hãy yêu cầu liên kết mới ở trang đăng nhập.','This link is invalid, expired or already used. Request a new one from the sign-in page.')}}</p>
  <p v-else-if="state==='done'" role="status">{{t('Đã đặt mật khẩu mới. Tất cả phiên đăng nhập cũ đã bị đăng xuất. Hãy đăng nhập lại.','Your new password is set. All earlier sessions were signed out. Please sign in again.')}}</p>
  <form v-else @submit.prevent="submit"><fieldset :disabled="busy">
   <label v-if="needsMfa">{{t('Mã ứng dụng xác thực (6 số)','Authenticator code (6 digits)')}}<input v-model.trim="otp" inputmode="numeric" autocomplete="one-time-code" required pattern="[0-9]{6}" maxlength="6" data-field="reset-otp"></label>
   <label>{{t('Mật khẩu mới (ít nhất 12 ký tự)','New password (at least 12 characters)')}}<input type="password" v-model="password" autocomplete="new-password" required minlength="12" maxlength="1024" data-field="reset-password"></label>
   <label>{{t('Xác nhận mật khẩu mới','Confirm new password')}}<input type="password" v-model="confirm" autocomplete="new-password" required minlength="12" maxlength="1024"></label>
   <p>{{t('Đặt lại mật khẩu sẽ đăng xuất tất cả các phiên.','Resetting signs out all sessions.')}}</p>
   <p v-if="error" role="alert">{{error}}</p>
   <button type="submit">{{busy?t('Đang lưu…','Saving…'):t('Đặt mật khẩu mới','Set new password')}}</button>
  </fieldset></form>
  <button type="button" class="forgot-link" @click="$emit('back')">{{t('Về trang đăng nhập','Go to sign in')}}</button>
 </div>`
};
