# Đăng nhập là khách hàng / đại lý (login-as)

Quản trị viên mở panel với tư cách một khách hàng hoặc đại lý để hỗ trợ họ, giống "Đăng nhập là khách hàng" của Plesk,
nhưng có rào chắn an toàn. Tính năng bật mặc định; `ESC_PANEL_LOGIN_AS=0` tắt hẳn, `ESC_PANEL_LOGIN_AS_MINUTES` (5–60, mặc định 30) đổi thời hạn.

## Thiết kế

- **Phiên riêng của người được đăng nhập.** Server tạo một dòng `panel_sessions` thuộc tài khoản đích, có thêm
  `impersonator_account_id` (quản trị viên) và `impersonator_session_id` (phiên của quản trị viên). Vì phiên thuộc tài khoản đích,
  mọi truy vấn dùng đúng tenant và quyền của họ: **cách ly tenant không đổi**, không có đường "admin bypass" nào.
- **Chỉ Admin bắt đầu được**, chỉ với tài khoản **Customer hoặc Reseller đang bật**. Không thể đăng nhập là Admin khác hay chính mình.
- **Xác nhận lại (step-up) mỗi lần bắt đầu.** Khi công tắc ẩn MFA (`ESC_PANEL_MFA_DISABLED=1`) đang bật, bước này là nhập lại **mật khẩu của chính quản trị viên** (không cần MFA, không cần quản trị viên đã đăng ký MFA); mọi quy tắc còn lại giữ nguyên. Khi MFA bật: Cần mã TOTP 6 số mới của chính quản trị viên (không nhận mã khôi phục). Mã bị
  tiêu hủy theo cùng quy tắc `last_counter` như đăng nhập nên không dùng lại được, kể cả mã vừa dùng để đăng nhập (đợi mã kế tiếp, tối đa 30 giây).
  Quản trị viên chưa bật MFA thì không bắt đầu được. Đoán mã dùng chung hạn mức thử của đăng nhập và giới hạn 20 yêu cầu/phút.
- **Ngắn và cố định.** 30 phút, token và dòng phiên cùng hết hạn; `session/extend` bị chặn và `ExtendAsync` bỏ qua dòng này.
  Không tạo thiết bị tin cậy và không đặt cookie thiết bị. Mỗi phiên quản trị chỉ có một phiên đăng nhập-là tại một thời điểm (bắt đầu lại sẽ thu hồi phiên cũ).
- **Gắn với phiên của quản trị viên.** `IsActiveAsync` chỉ coi phiên là còn hiệu lực khi phiên quản trị gốc còn hiệu lực, quản trị viên còn bật và còn là Admin.
  Đăng xuất, thu hồi phiên, khóa tài khoản hay hạ vai trò quản trị viên đều làm phiên đăng nhập-là mất hiệu lực ngay. Đăng xuất cũng thu hồi rõ ràng.
  Token mang claim `imp` (đã ký) và phải khớp với dòng phiên; token thường không dùng được cho phiên này và ngược lại.
- **Việc bị cấm trong phiên** (HTTP 403, `login_as_restricted`, có ghi nhật ký): toàn bộ `/api/v1/auth/*` trừ `GET /auth/me` và
  `POST /auth/impersonation/stop` (tức là đổi/đặt lại mật khẩu, MFA, thiết bị tin cậy, danh sách và thu hồi phiên, gia hạn, đăng xuất, bắt đầu phiên lồng nhau),
  cùng `/api/v1/admin/accounts*`, `/admin/partner-clients*` và `/admin/integrations*` (tạo tài khoản/đổi vai trò/khóa, khóa API). Mọi thứ khác hoạt động đúng như với chính người đó.
- **Nhật ký.** `loginas.start` / `loginas.stop` (actor = quản trị viên, target = tài khoản đích), và mỗi yêu cầu thay đổi dữ liệu
  (không phải GET/HEAD/OPTIONS) ghi `loginas.<METHOD> <đường dẫn>` với actor = quản trị viên, target = tài khoản đích, kết quả success/denied/failure.
  Không ghi nội dung yêu cầu hay chuỗi truy vấn. Các sự kiện nghiệp vụ thông thường vẫn ghi theo tài khoản đích; dòng `loginas.*` cùng thời điểm cho biết ai thực sự thao tác.
- **Giao diện.** Nút "Đăng nhập là khách hàng" (danh sách khách hàng) và "Đăng nhập là đại lý" (danh sách đại lý, và dòng khách hàng của đại lý khi có đúng một tài khoản)
  mở hộp thoại nhập mã MFA. Sau khi bắt đầu, thanh đỏ cố định "Bạn đang đăng nhập với tư cách X" nằm ở đầu nội dung của **mọi trang**, có đếm ngược và nút **Thoát · Trở lại quản trị viên**. Token chỉ nằm trong bộ nhớ trang
  (không lưu trữ); tải lại trang quay về quản trị viên. Hết 30 phút hoặc bị từ chối cũng tự quay về quản trị viên.

## API

| Yêu cầu | Ý nghĩa |
|---|---|
| `POST /api/v1/auth/impersonation/start` `{targetAccountId, totpCode}` (token quản trị) | 200 `{session, target, administrator}`; 403 (`mfa_required` khi mã sai/đã dùng/chưa bật MFA); 429 |
| `POST /api/v1/auth/impersonation/stop` (token của phiên đăng nhập-là) | 204; chỉ kết thúc phiên đăng nhập-là, không đụng phiên quản trị |

## Nâng cấp

Áp dụng migration `051_login_as.sql` (thêm 2 cột nullable vào `panel_sessions`) **trước** khi triển khai API mới. Phiên hiện có không đổi.

## Cố ý chưa làm

- Không có cấu hình riêng cho từng quản trị viên hay danh sách cho phép; mọi Admin có MFA đều dùng được.
- Không chặn xem/đặt lại thông tin đăng nhập FTP/CSDL của chính khách hàng (khách hàng cũng tự làm được; mọi lần đều được ghi nhật ký).
- Nhật ký chưa có trang xem riêng; xem qua trang Nhật ký hoạt động bằng bộ lọc `loginas.start`/`loginas.stop` (lọc chính xác theo tên thao tác).
- Dòng khách hàng của đại lý có nhiều tài khoản đăng nhập vẫn tắt (chọn từ danh sách Khách hàng).
