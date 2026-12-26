# Tạm tắt MFA (ESC_PANEL_MFA_DISABLED)

Công tắc **tạm thời và đảo ngược được** để ẩn xác thực hai lớp (MFA). Mặc định **TẮT công tắc** (MFA hoạt động bình thường); không đặt biến thì không có gì thay đổi.

## Bật / tắt

| Việc | Cách làm |
| --- | --- |
| Tạm tắt MFA | Đặt biến môi trường của dịch vụ API `ESC_PANEL_MFA_DISABLED=1` (đúng giá trị `1`), rồi khởi động lại API. |
| Bật lại MFA | Xóa biến (hoặc đặt giá trị khác `1`), khởi động lại API. Không cần đăng ký lại: khóa bí mật và mã khôi phục đã lưu không bị đụng tới. |

Trên máy chủ production khi đổi biến môi trường: dừng dịch vụ agent trước (nó phụ thuộc API), rồi dừng/khởi động API (xem ghi chú triển khai).

## Khi công tắc bật

- **Đăng nhập chỉ bằng mật khẩu** cho mọi tài khoản, kể cả quản trị viên. Không bắt đăng ký MFA, không hỏi mã. Mã MFA hoặc mã khôi phục do trình duyệt gửi kèm bị bỏ qua (mã khôi phục không bị tiêu hao).
- Giới hạn số lần đăng nhập/khóa tạm thời theo tài khoản, rate limit và phiên (hết hạn, tối đa 12 giờ) **vẫn áp dụng** như cũ.
- Giao diện ẩn: ô mã xác thực, mã khôi phục, tùy chọn "ghi nhớ thiết bị" và mục "Xác thực hai yếu tố" trong trang Tài khoản. API `/api/v1/auth/mfa/begin` và `/confirm` trả `409 {"code":"mfa_disabled"}`. Không tạo thêm thiết bị tin cậy mới; thiết bị đã nhớ vẫn dùng được tới hết hạn (và vẫn hỏi lại MFA sau khi bật lại nếu hết hạn).
- Quản trị viên thấy huy hiệu nhỏ **"MFA tạm tắt"** trên thanh trên cùng.
- **Đăng nhập là khách hàng/đại lý (login-as) vẫn dùng được nhưng đổi bước xác nhận**: thay vì mã MFA mới, quản trị viên phải nhập lại **mật khẩu quản trị** của chính mình (sai thì 403 `password_required`, ghi nhật ký `loginas.start` bị từ chối; dùng chung hạn mức thử đăng nhập). Mọi rào chắn khác giữ nguyên (xem docs/login-as.md).
- Đặt lại mật khẩu bằng mã khôi phục vẫn hoạt động như cũ (đường khôi phục, không phải bước đăng nhập).
- Dữ liệu MFA đã lưu (`account_totp`, `account_recovery_codes`, bộ đếm mã) **không bị đọc, đổi hay xóa**.

## Cảnh báo và nhật ký

- Khi API khởi động với công tắc bật, ghi log mức **Critical**: `SECURITY WARNING: ESC_PANEL_MFA_DISABLED=1 ...`.
- Mỗi lần quản trị viên đăng nhập chỉ bằng mật khẩu: một sự kiện kiểm toán `auth.login.mfa_bypassed` (outcome `success`) và một dòng log `SECURITY: administrator ... signed in with the password only`.
- `/api/v1/health` và `/api/v1/auth/me` có thêm `mfaDisabled` (true/false); `mfaRequired` là false khi công tắc bật.

## Kiểm thử

- `tests/Core.Tests/MfaPolicyTests.cs`: chỉ giá trị `1` bật công tắc; công tắc không còn tắt login-as.
- `tests/Fleet.Integration/MfaSwitchSmoke.cs` (MariaDB): đăng nhập chỉ mật khẩu, dữ liệu MFA không đổi, bật lại thì mã cũ dùng được, không cần đăng ký lại.
- `src/Web/tests/mfa-switch.cjs` (Playwright, cần `npm run build`): giao diện ẩn đúng khi bật, giữ nguyên khi tắt.
