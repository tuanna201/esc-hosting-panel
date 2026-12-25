# FTP Access (Plesk-style) — nhiều tài khoản FTPS mỗi website

Trạng thái: chỉ bật trên VM Windows QA (cùng cổng `ESC_AGENT_LAB_FTP=DISPOSABLE_VM_ONLY` như FTPS trước đây). Chưa triển khai production.

## Trang quản trị
Menu *Tên miền → FTP* (khách hàng: *FTP / SFTP*) hiển thị như trang **FTP Access** của Plesk:

- Danh sách: tên người dùng, loại (FTPS/SFTP), thư mục gốc, quyền (đọc / đọc và ghi), trạng thái (hoạt động, tạm ngừng, đang tạo mật khẩu, đang xóa), ngày tạo, cột mật khẩu. Tìm kiếm theo tên hoặc thư mục, sắp xếp theo cột, phân trang, chọn nhiều dòng.
- Bộ lọc theo thuê bao: nếu thuê bao có nhiều tên miền, ô chọn tên miền đổi nhanh giữa các website của cùng thuê bao (không bao giờ liệt kê website của thuê bao/khách hàng khác).
- Ngăn **Thêm / Sửa tài khoản FTP**: tên người dùng (3–20 ký tự, bắt đầu bằng chữ cái, không dùng tên hệ thống), thư mục gốc (tương đối trong thư mục website), quyền, kích hoạt ngay.
- Thao tác hàng loạt và từng dòng: Xóa, Kích hoạt, Tạm ngừng, Đổi mật khẩu — đều có hộp xác nhận.
- Mật khẩu: **do Agent tự sinh (40 ký tự) và chỉ hiển thị một lần** (ẩn/hiện, sao chép, thang độ mạnh). Panel không nhận, không lưu, không ghi log mật khẩu do người dùng nhập; đây là chính sách bảo mật có từ trước (đồng bộ với mật khẩu CSDL) và được giữ nguyên.

## Mô hình dữ liệu (migration 057)
`website_transfer_access` nay cho phép nhiều dòng `ftp` mỗi website (mọi tài khoản chung một cổng FTPS của website). SFTP vẫn một hồ sơ mỗi website (khóa duy nhất sinh tự động). Cột mới: `home_dir`, `permission`, `password_pending`, `password_issued_utc`, `removal_requested_utc`, `removal_operation_id`. Tài khoản cũ giữ nguyên (thư mục gốc = document root, đọc/ghi). Hạn mức *Số tài khoản FTP/SFTP mỗi website* của gói dịch vụ và giới hạn gói đại lý áp dụng cho mọi tài khoản.

## API (đều cần phiên đăng nhập, kiểm tra thành viên tenant và website trong cùng transaction)
- `GET  /api/v1/tenants/{t}/websites/{s}/transfer-access` — danh sách (có thêm `homeDir`, `permission`, `createdUtc`, `passwordPending`, `passwordIssued`, `removing`).
- `POST /…/ftp-accounts` `{loginName, homeDir, permission, enabled}`.
- `PATCH /…/ftp-accounts/{id}` `{homeDir, permission}` (tên đăng nhập không đổi được).
- `POST /…/ftp-accounts/bulk` `{action: enable|disable|remove|resetPassword, accessIds[]}`.
- `POST /…/transfer-access/{id}/credential/reveal` — xem mật khẩu một lần (trong 15 phút).
Mọi thao tác ghi nhật ký kiểm toán `ftp.account.*` (không có mật khẩu).

## Agent
Mỗi lần đồng bộ, Agent áp dụng toàn bộ trạng thái mong muốn: ràng buộc FTPS trên IIS, một luật cấp phép cho mỗi tài khoản (`Read` hoặc `Read, Write`), một tài khoản Windows do panel quản lý (có tệp đánh dấu theo website), và quyền NTFS **chỉ trên thư mục gốc của tài khoản đó** (Read: đọc/liệt kê; Read-write: Modify). Quy tắc an toàn:

- Thư mục gốc được kiểm tra lại ở Agent: không `..`, không ổ đĩa/luồng dữ liệu thay thế, không tên thiết bị Windows, không junction/symlink dọc đường đi; chỉ tạo thư mục thiếu bên dưới document root.
- Chỉ tài khoản có tệp đánh dấu đúng website mới bị sửa/xóa; tên trùng tài khoản Windows không do panel quản lý bị từ chối.
- Mật khẩu chỉ sinh cho tài khoản được panel đánh dấu (mới, kích hoạt lần đầu, đổi mật khẩu); đồng bộ khác không đổi mật khẩu của ai.
- Xóa: Agent gỡ quyền thư mục, luật IIS và tài khoản Windows; dòng trong panel chỉ bị xóa sau khi Agent báo hoàn tất thành công. Tên đăng nhập dùng lại được sau đó. Tệp website không bị xóa.

## Giới hạn đã biết
- Người dùng FTPS vào thư mục gốc IIS của website (chế độ cách ly *None*) và chỉ có quyền NTFS trên thư mục riêng của họ; chưa "nhốt" (chroot) như Plesk. Cách ly bằng thư mục ảo `LocalUser` sẽ lộ thư mục qua HTTP nên chưa dùng.
- Chưa có hạn mức dung lượng riêng cho từng tài khoản FTP (chưa có cơ chế thực thi; không hiển thị cột giả).
- Tên đăng nhập tài khoản Windows tối đa 20 ký tự: tài khoản FTPS mặc định của website mới nay là `esc` + 17 ký tự hex (20 ký tự). Migration 057 rút gọn các tên mặc định cũ (27 ký tự) chưa từng kích hoạt; tên đã kích hoạt giữ nguyên.
- Không thử trên máy chủ thật trong phiên này; phần Agent chỉ biên dịch và chạy test logic, cần QA trên VM Windows dùng một lần.
