# Khôi phục mật khẩu

Có ba đường, đều thu hồi mọi phiên đăng nhập và thiết bị tin cậy của tài khoản, xóa khóa đăng nhập sai và ghi nhật ký (`auth.password.*`, `account.password.temporary`).

| Đường | Ai dùng | Cần gì |
|---|---|---|
| **Quên mật khẩu qua email** | Người dùng tự làm ở trang đăng nhập | Cài đặt email (SMTP), email liên hệ của tài khoản, `ESC_PANEL_SIGNIN_HTTPS_HOST` |
| **Mật khẩu tạm do quản trị viên cấp** | Quản trị viên, khi chưa có SMTP hoặc khách mất email | Mã xác thực của admin (hoặc mật khẩu admin nếu `ESC_PANEL_MFA_DISABLED=1`) |
| **Mã khôi phục MFA** (có sẵn từ trước) | Người đã bật MFA và còn mã khôi phục | Mã khôi phục + mã 6 số |

## Quên mật khẩu qua email
1. Người dùng nhập tên đăng nhập hoặc email. Câu trả lời **luôn giống nhau**, kể cả khi tài khoản không tồn tại, bị tắt hoặc chưa có email. Việc tra cứu và gửi thư chạy sau khi trả lời.
2. Chỉ tài khoản **đang bật** và có **email liên hệ** (trang khách hàng/đại lý) nhận thư. Tài khoản import từ Plesk phải được bật trước.
3. Token 32 byte ngẫu nhiên, chỉ lưu SHA-256, dùng một lần, hết hạn sau 45 phút. Yêu cầu mới vô hiệu hóa liên kết cũ. Tối đa 3 liên kết/giờ cho mỗi tài khoản (quản trị viên gửi thư mời không bị giới hạn này). Giới hạn theo địa chỉ IP: 10 yêu cầu/10 phút cho trang quên mật khẩu, 10/phút cho trang đặt lại.
4. Liên kết có dạng `https://<ESC_PANEL_SIGNIN_HTTPS_HOST>/#reset=<token>`. Máy chủ lấy host từ cấu hình, không bao giờ từ header `Host`. Token nằm trong phần `#` nên không vào nhật ký truy cập hay header Referer; trang xóa nó khỏi thanh địa chỉ ngay.
5. Tài khoản đã bật MFA vẫn phải nhập mã 6 số khi đặt lại, trừ khi `ESC_PANEL_MFA_DISABLED=1`.
6. Mật khẩu mới tối thiểu 12 ký tự.

## Cài đặt email (SMTP)
Menu **Cài đặt → Cài đặt email (SMTP)** (chỉ admin): máy chủ, cổng, mã hóa (STARTTLS hoặc không mã hóa cho relay nội bộ, khi đó không được đăng nhập), tên đăng nhập, mật khẩu, email và tên người gửi, nút **Gửi thử**. Cổng 465 (TLS ngầm) chưa hỗ trợ; dùng 587/STARTTLS.

- Mật khẩu SMTP được mã hóa AES-256-GCM trong bảng `mail_settings`, không bao giờ trả về qua API và không ghi log. Khóa lấy từ `ESC_PANEL_SETTINGS_KEY` (base64, 32 byte) hoặc, nếu không có, suy ra từ `ESC_PANEL_MFA_KEY` đã có sẵn.
- Thứ tự ưu tiên: biến môi trường `ESC_PANEL_SMTP_HOST`, `_PORT`, `_TLS` (`starttls`/`none`), `_USER`, `_PASSWORD` (hoặc `_PASSWORD_FILE`), `_FROM`, `_FROM_NAME` > cài đặt trong giao diện > cấu hình SMTP của Trung tâm cảnh báo (`ESC_PANEL_ALERT_SMTP_*` + `ESC_PANEL_ALERT_FROM`).

## Mật khẩu tạm
Trang Khách hàng (nút **Mật khẩu**) hoặc danh sách tài khoản (**Mật khẩu tạm / email**): xác nhận bằng mã xác thực 6 số của admin; khi MFA đang tắt thì bằng mật khẩu admin. Panel tạo mật khẩu ngẫu nhiên 20 ký tự, hiển thị đúng một lần. Chủ tài khoản đăng nhập bằng mật khẩu tạm sẽ chỉ thấy màn hình đặt mật khẩu mới; mọi API khác bị từ chối cho đến khi đổi xong. Hộp thoại cũng có nút **Gửi email đặt mật khẩu** và tùy chọn bật tài khoản đang tắt.

## Lưu ý vận hành
- Migration `057_temp_password_email_reset.sql` thêm cột `panel_accounts.must_change_password` và các bảng `mail_settings`, `password_reset_tokens`. Trình chạy migration yêu cầu số liên tục: PR khác cũng dùng 057 thì phải đổi số một trong hai.
- Khi có proxy phía trước, mọi yêu cầu có thể cùng một địa chỉ IP nguồn; giới hạn theo tài khoản (3 liên kết/giờ) vẫn có tác dụng.
- Đăng nhập production yêu cầu tài khoản đã bật MFA (trừ khi `ESC_PANEL_MFA_DISABLED=1`); điều này không thay đổi.
