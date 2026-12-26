// Pure rules for the customer removal dialog (docs/customer-removal.md). No network, DOM or storage access.
import { removalProgress } from './resellers.js';

export { removalProgress };

// The person must type the customer's username (and a fresh authenticator code while MFA is on) before the button works.
export function customerRemovalReady({ username, info, typed, code }) {
  if (!username || !info?.enabled) return false;
  if (info.status?.state && !['cancelled', 'completed'].includes(info.status.state)) return false;
  if (String(typed ?? '') !== username) return false;
  return !info.mfaRequired || /^\d{6}$/.test(String(code ?? '').trim());
}

export function customerRemovalError(status, code, vi) {
  if (status === 403 && code === 'mfa_required') return vi ? 'Mã xác thực không đúng hoặc đã được dùng. Đợi mã mới rồi thử lại.' : 'The code is wrong or already used. Wait for the next code and try again.';
  if (status === 403) return vi ? 'Bạn không có quyền.' : 'Not allowed.';
  if (status === 429) return vi ? 'Quá nhiều lần thử. Hãy đợi vài phút.' : 'Too many attempts. Wait a few minutes.';
  if (status === 404) return vi ? 'Không tìm thấy khách hàng.' : 'Customer not found.';
  if (status === 400) return vi ? 'Tên người dùng xác nhận không khớp.' : 'The confirmation username does not match.';
  if (status === 409) {
    if (code === 'customer_removal_disabled') return vi ? 'Tính năng gỡ bỏ khách hàng đang tắt trên máy chủ.' : 'Customer removal is switched off on the server.';
    if (code === 'customer_removal_alreadyRemoving') return vi ? 'Khách hàng này đang được gỡ bỏ.' : 'This customer is already being removed.';
    if (code === 'customer_removal_conflict') return vi ? 'Có tác vụ đang chạy trên thuê bao của khách. Đợi xong rồi thử lại.' : "A job is running on one of the customer's subscriptions. Try again when it has finished.";
    return vi ? 'Không thể thực hiện lúc này.' : 'This cannot be done right now.';
  }
  return vi ? 'Không thực hiện được yêu cầu.' : 'The request failed.';
}

export function canCancel(info) { return !!info?.status?.canCancel; }
