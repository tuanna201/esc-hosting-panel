// Contact details of customer and reseller accounts (admin-only API: /api/v1/admin/accounts/{id}/contact).
// Plain-text limits mirror the server's ContactProfile.Normalize; the server is the authority.
export const LIMITS = { contactName: 200, email: 254, company: 200, phone: 40, address: 300, city: 100, stateProvince: 100, postalCode: 20, extraInfo: 2000, ownerDescription: 2000 };
export const FIELDS = Object.keys(LIMITS);
export const COUNTRIES = [['VN', 'Việt Nam', 'Vietnam'], ['US', 'Hoa Kỳ', 'United States'], ['SG', 'Singapore', 'Singapore'], ['JP', 'Nhật Bản', 'Japan'],
 ['KR', 'Hàn Quốc', 'South Korea'], ['CN', 'Trung Quốc', 'China'], ['TH', 'Thái Lan', 'Thailand'], ['MY', 'Malaysia', 'Malaysia'], ['ID', 'Indonesia', 'Indonesia'],
 ['PH', 'Philippines', 'Philippines'], ['LA', 'Lào', 'Laos'], ['KH', 'Campuchia', 'Cambodia'], ['AU', 'Úc', 'Australia'], ['GB', 'Vương quốc Anh', 'United Kingdom'],
 ['DE', 'Đức', 'Germany'], ['FR', 'Pháp', 'France'], ['CA', 'Canada', 'Canada'], ['IN', 'Ấn Độ', 'India'], ['TW', 'Đài Loan', 'Taiwan'], ['HK', 'Hồng Kông', 'Hong Kong']];

export const emptyContact = () => ({ contactName: '', email: '', company: '', phone: '', address: '', city: '', stateProvince: '', postalCode: '', country: '', extraInfo: '', ownerDescription: '' });
export const fromServer = data => ({ ...emptyContact(), ...Object.fromEntries(Object.entries(data ?? {}).filter(([k, v]) => k in emptyContact() && typeof v === 'string')) });

export const isEmail = value => /^[^\s@<>,;"]{1,64}@[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)+$/.test(value) && value.length <= 254;
const CONTROL = /[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f]/;

// Returns { field: 'required'|'invalid'|'long' } for each problem; {} means the draft can be sent.
export function validateContact(draft) {
 const errors = {};
 const text = key => String(draft?.[key] ?? '').trim();
 for (const key of FIELDS) {
  const value = text(key);
  if (value.length > LIMITS[key]) errors[key] = 'long';
  else if (CONTROL.test(value) || (key !== 'address' && key !== 'extraInfo' && key !== 'ownerDescription' && /[\r\n]/.test(value))) errors[key] = 'invalid';
 }
 if (!text('contactName')) errors.contactName = 'required';
 if (!text('email')) errors.email = 'required';
 else if (!errors.email && !isEmail(text('email'))) errors.email = 'invalid';
 if (text('phone') && !/^[0-9 +().-]+$/.test(text('phone'))) errors.phone = 'invalid';
 if (draft?.country && !/^[A-Za-z]{2}$/.test(String(draft.country))) errors.country = 'invalid';
 return errors;
}

// Empty strings become null so the server stores "not set".
export function contactPayload(draft) {
 const out = {};
 for (const key of [...FIELDS, 'country']) { const value = String(draft?.[key] ?? '').trim(); out[key] = value === '' ? null : value; }
 return out;
}

export const CONTACT_ERRORS = {
 required: ['Trường này bắt buộc.', 'This field is required.'],
 invalid: ['Giá trị không hợp lệ.', 'Invalid value.'],
 long: ['Giá trị quá dài.', 'Value is too long.']
};
