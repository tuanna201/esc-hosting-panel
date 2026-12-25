import { COUNTRIES, CONTACT_ERRORS, LIMITS } from './contactProfile.js';

// Contact form fields shared by Add customer, Add reseller and Edit contact information.
// `modelValue` is the draft object from emptyContact(); `errors` comes from validateContact().
export default {
 props: { modelValue: Object, lang: String, disabled: Boolean, errors: { type: Object, default: () => ({}) } },
 setup(props) {
  const t = (vi, en) => props.lang === 'vi' ? vi : en;
  const message = key => props.errors[key] ? CONTACT_ERRORS[props.errors[key]][props.lang === 'vi' ? 0 : 1] : '';
  return { t, message, COUNTRIES, LIMITS };
 },
 template: `<div class="contact-fields">
  <fieldset :disabled="disabled"><legend>{{t('Thông tin liên hệ','Contact information')}}</legend>
   <label>{{t('Tên liên hệ','Contact name')}} *<input v-model="modelValue.contactName" required :maxlength="LIMITS.contactName" autocomplete="off" :aria-invalid="!!errors.contactName"></label>
   <p v-if="errors.contactName" role="alert">{{message('contactName')}}</p>
   <label>{{t('Địa chỉ email','Email address')}} *<input type="email" v-model="modelValue.email" required :maxlength="LIMITS.email" autocomplete="off" :aria-invalid="!!errors.email"></label>
   <p v-if="errors.email" role="alert">{{message('email')}}</p>
   <label>{{t('Tên công ty','Company name')}}<input v-model="modelValue.company" :maxlength="LIMITS.company" :aria-invalid="!!errors.company"></label>
   <p v-if="errors.company" role="alert">{{message('company')}}</p>
   <label>{{t('Số điện thoại','Phone')}}<input type="tel" v-model="modelValue.phone" :maxlength="LIMITS.phone" :aria-invalid="!!errors.phone"></label>
   <p v-if="errors.phone" role="alert">{{message('phone')}}</p>
   <label>{{t('Địa chỉ','Address')}}<textarea rows="2" v-model="modelValue.address" :maxlength="LIMITS.address" :aria-invalid="!!errors.address"></textarea></label>
   <p v-if="errors.address" role="alert">{{message('address')}}</p>
   <label>{{t('Thành phố','City')}}<input v-model="modelValue.city" :maxlength="LIMITS.city" :aria-invalid="!!errors.city"></label>
   <label>{{t('Tỉnh/Bang','State/Province')}}<input v-model="modelValue.stateProvince" :maxlength="LIMITS.stateProvince" :aria-invalid="!!errors.stateProvince"></label>
   <label>{{t('Mã bưu chính','Postal code')}}<input v-model="modelValue.postalCode" :maxlength="LIMITS.postalCode" :aria-invalid="!!errors.postalCode"></label>
   <label>{{t('Quốc gia','Country')}}<select v-model="modelValue.country"><option value="">{{t('Chưa chỉ định','Not specified')}}</option>
    <option v-for="c in COUNTRIES" :key="c[0]" :value="c[0]">{{lang==='vi'?c[1]:c[2]}}</option></select></label>
   <label>{{t('Thông tin bổ sung','Additional information')}}<textarea rows="3" v-model="modelValue.extraInfo" :maxlength="LIMITS.extraInfo" :aria-invalid="!!errors.extraInfo"></textarea></label>
   <p v-if="errors.extraInfo" role="alert">{{message('extraInfo')}}</p>
  </fieldset>
  <fieldset :disabled="disabled"><legend>{{t('Thông tin cho quản trị viên','Administrator-only information')}}</legend>
   <label>{{t('Mô tả','Description')}}<textarea rows="3" v-model="modelValue.ownerDescription" :maxlength="LIMITS.ownerDescription" :aria-invalid="!!errors.ownerDescription"></textarea></label>
   <p v-if="errors.ownerDescription" role="alert">{{message('ownerDescription')}}</p>
  </fieldset>
  <label class="check"><input type="checkbox" disabled> {{t('Kích hoạt tài khoản bằng e-mail (chưa hỗ trợ: panel chưa có luồng gửi e-mail cho tài khoản)','Activate account by email (not supported yet: the panel has no account e-mail flow)')}}</label>
 </div>`
};
