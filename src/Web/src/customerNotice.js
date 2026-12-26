// Pure rules for the customer announcement dialog (docs/customer-notices.md). No network, DOM or storage access.
export const MAX_SUBJECT = 120, MAX_BODY = 5000;

export function noticeReady({ subject, body, audience, confirmed, mfaRequired, code, support }) {
  if (!support?.enabled || !support.mailConfigured) return false;
  if (!String(subject ?? '').trim() || String(subject).length > MAX_SUBJECT) return false;
  if (!String(body ?? '').trim() || String(body).length > MAX_BODY) return false;
  if (!audience || audience.recipients < 1 || audience.tooMany) return false;
  if (Number(confirmed) !== audience.recipients) return false;
  return !mfaRequired || /^\d{6}$/.test(String(code ?? '').trim());
}

export function noticeError(status, code, vi) {
  if (status === 403 && code === 'mfa_required') return vi ? 'Mã xác thực không đúng hoặc đã được dùng. Đợi mã mới rồi thử lại.' : 'The code is wrong or already used. Wait for the next code and try again.';
  if (status === 403) return vi ? 'Bạn không có quyền.' : 'Not allowed.';
  if (status === 429) return vi ? 'Quá nhiều lần thử. Hãy đợi vài phút.' : 'Too many attempts. Wait a few minutes.';
  if (status === 400) return vi ? 'Tiêu đề hoặc nội dung không hợp lệ.' : 'The subject or message is not valid.';
  if (status === 409) {
    if (code === 'notice_disabled') return vi ? 'Tính năng thông báo hàng loạt đang tắt trên máy chủ.' : 'Customer notices are switched off on the server.';
    if (code === 'not_configured') return vi ? 'Chưa cấu hình email gửi đi (Cài đặt → Cài đặt email).' : 'Outgoing e-mail is not configured (Settings → E-mail settings).';
    if (code === 'too_many') return vi ? 'Quá nhiều người nhận trong một lần gửi. Hãy chọn ít khách hơn.' : 'Too many recipients for one send. Select fewer customers.';
    if (code === 'no_recipients') return vi ? 'Không có khách hàng nào có email để gửi.' : 'No customer with an e-mail address to send to.';
    if (code === 'count_changed') return vi ? 'Số người nhận đã thay đổi. Xem lại số lượng rồi gửi lại.' : 'The number of recipients changed. Review the count and send again.';
    return vi ? 'Không thể thực hiện lúc này.' : 'This cannot be done right now.';
  }
  return vi ? 'Không thực hiện được yêu cầu.' : 'The request failed.';
}

export function noticeResultText(result, vi) {
  if (!result) return '';
  return vi ? `Đã gửi ${result.sent} email, lỗi ${result.failed}.` : `Sent ${result.sent} e-mails, ${result.failed} failed.`;
}
