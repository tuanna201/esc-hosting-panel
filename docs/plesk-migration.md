# Nhập dữ liệu từ Plesk (Plesk → ESC panel)

Trạng thái: **bước 1 (metadata) đã cài đặt, mặc định TẮT**. Bật bằng `ESC_PANEL_PLESK_IMPORT=1`. Plesk nguồn chỉ được **đọc**; không bao giờ ghi/xóa/tạo gì trên Plesk.

## 1. Có thể nhập những gì

| Dữ liệu | Bước 1 (đã làm) | Sau này |
|---|---|---|
| Khách hàng (customer) | Có: tài khoản + tenant ẩn + hồ sơ liên hệ | |
| Đại lý (reseller) | Có: tài khoản + gán khách hàng của đại lý | Thuê bao thuộc chính đại lý |
| Gói dịch vụ (service plan) | Có: tạo ở trạng thái **tắt**, hạn mức tạm | Ánh xạ hạn mức thật (cần mẫu dữ liệu thật) |
| Thuê bao (subscription) | Có: bản ghi `hosting_subscriptions`, **chưa tạo gì trên IIS** | |
| Domain chính | Có: tên thuê bao = domain chính | |
| Alias / addon domain, subdomain | Chỉ đếm, báo "hoãn" | Bước 2 |
| FTP, metadata database, DNS, mail | Không | Bước 2-3 |
| Tệp website, nội dung DB, hộp thư | Không | Bước 4 (qua dump/backup) |

## 2. Cách đọc dữ liệu: so sánh và khuyến nghị

| | Plesk REST API v2 (khuyến nghị cho bước 1) | Tệp dump `pmm` (backup xuất ra) |
|---|---|---|
| Ưu | Đọc trực tiếp, xem trước nhanh, chạy lại được, không cần chuyển tệp lớn | Có cả tệp, DB, mail; không cần mở API ra mạng |
| Nhược | Khóa API của Plesk **không có chế độ chỉ-đọc** (khóa có quyền của người tạo); không chứa nội dung tệp/DB | Định dạng XML phức tạp, theo phiên bản; tệp lớn; phải xuất thủ công |
| Dùng cho | khách hàng, đại lý, gói, thuê bao, domain | nội dung website/DB/mail (bước 4) |

Vì khóa Plesk không giới hạn được quyền, việc "chỉ đọc" được đảm bảo **ở phía ESC**: client chỉ gửi các yêu cầu cố định trong danh sách trắng (`GET /api/v2/server`, `/clients`, `/domains` và một lệnh CLI đọc `service_plan --list`), không theo redirect, giới hạn kích thước phản hồi 20 MB, timeout 30 giây. Có kiểm thử khẳng định đúng những yêu cầu này.

### Khóa API
- Người dùng tự tạo trên Plesk (Tools & Settings → Remote API / hoặc lệnh `plesk bin secret_key -c -ip-address <IP máy chủ ESC>`), **gắn với IP của ESC panel**, và **xóa khóa sau khi nhập xong**.
- Nhập khóa vào ô mật khẩu của trang "Nhập từ Plesk" mỗi lần dùng. Khóa nằm trong body của yêu cầu HTTPS, chỉ sống trong yêu cầu đó: **không lưu DB, không ghi log/audit/báo cáo, không đưa vào git**. Trang xóa ô khóa sau khi nhập và khi rời trang.
- Chỉ kết nối tới host nằm trong `ESC_PANEL_PLESK_ALLOWED_HOSTS` (danh sách phân cách dấu phẩy) để tính năng không bị dùng để dò máy khác. Chỉ HTTPS (cổng 8443); HTTP cần `ESC_PANEL_PLESK_ALLOW_HTTP=1` (không khuyến nghị: khóa đi dạng rõ). Chứng chỉ tự ký của Plesk: đặt `ESC_PANEL_PLESK_TLS_SHA256` = vân tay SHA-256 của chứng chỉ để ghim.

## 3. Ánh xạ khái niệm

| Plesk | ESC panel |
|---|---|
| client type `customer` | tài khoản role `Customer` + tenant `plesk-<username>` (ẩn, giữ cô lập tenant) + `account_contact_profiles` |
| client type `reseller` | tài khoản role `Reseller`; khách hàng có `owner_id` = đại lý được gán vào đại lý qua `account_tenants` |
| client type `admin` | **không bao giờ nhập** |
| service plan | `hosting_service_plans` mã `plesk-<tên>`, **enabled=0**, hạn mức tạm; gói không rõ → `plesk-unknown-plan` |
| subscription (domain chính, `base_domain_id=0`) | `hosting_subscriptions`, `external_source='plesk'`, `external_service_id='<host>-d<id>'`; trạng thái khác "bình thường" → `suspended` |
| domain alias / addon | chỉ đếm (hoãn) |

Thuê bao thuộc đại lý hoặc thuộc chủ không nhập được sẽ bị **bỏ qua kèm lý do** trong báo cáo.

## 4. Xung đột, mật khẩu, tenant

- **Trùng tên**: username/tenant/mã gói đã có trong panel mà không do import Plesk tạo → "xung đột", **bỏ qua, không ghi đè**; thuê bao của khách đó cũng bị bỏ qua. Không tự đổi tên.
- **Mật khẩu**: hash Plesk không dùng lại được. Tài khoản tạo ra ở trạng thái **tắt** với mật khẩu ngẫu nhiên không ai biết; không có mật khẩu rõ nào được đọc hay lưu. Để chủ tài khoản vào được: quản trị viên nhập email liên hệ, **bật tài khoản**, rồi dùng nút **Mật khẩu → Gửi email đặt mật khẩu** (cần Cài đặt email/SMTP) hoặc **Tạo mật khẩu tạm** (hộp thoại cũng có tùy chọn bật tài khoản). Xem `docs/password-recovery.md`.
- **Cô lập tenant**: mỗi khách hàng một tenant riêng; đại lý chỉ được gắn vào tenant của khách của nó. Không có quyền nào được cấp rộng hơn dữ liệu nguồn.
- **E-mail** sai/thiếu: vẫn tạo tài khoản, bỏ hồ sơ liên hệ và cảnh báo trong báo cáo.

## 5. Chạy lại (idempotent), xem trước, kiểm toán, hoàn tác

- **Xem trước (dry-run)**: `POST /api/v1/admin/plesk-import/preview` đọc Plesk, so với panel và trả số lượng + danh sách từng mục (tạo / đã nhập / xung đột / bỏ qua + lý do). Không ghi gì vào panel (chỉ một dòng audit).
- **Nhập**: `POST .../run` cần `confirm=true`; toàn bộ trong **một giao dịch** DB; đọc lại trạng thái hiện tại trong giao dịch trước khi ghi. Mỗi đối tượng tạo ra được ghi vào sổ `plesk_import_items` (gắn `run_id`).
- **Chạy lại**: mục đã có trong sổ (của lần nhập chưa rollback) hiển thị "đã nhập" và không tạo lại; thêm khách mới ở Plesk thì lần sau chỉ tạo phần mới.
- **Audit**: `plesk.import.test|preview|run|rollback` trong `audit_events`, kèm `run_id`; không có khóa hay dữ liệu cá nhân.
- **Rollback**: `POST .../runs/{id}/rollback` (cần `confirm=true`) chỉ xóa đối tượng nằm trong sổ của lần đó, thứ tự thuê bao → gán đại lý → tài khoản/tenant → gói. Đối tượng đã có phụ thuộc (website, thành viên khác, thuê bao khác) được **giữ lại và báo "kept"**, không xóa cưỡng bức.

## 6. Bảng/migration

`055_plesk_import.sql`: `plesk_import_runs`, `plesk_import_items` (thêm mới, không sửa bảng cũ).

## 7. Cấu hình

| Biến | Ý nghĩa |
|---|---|
| `ESC_PANEL_PLESK_IMPORT=1` | bật tính năng (mặc định tắt: API trả 404) |
| `ESC_PANEL_PLESK_ALLOWED_HOSTS` | host Plesk được phép, ví dụ `103.45.229.16` |
| `ESC_PANEL_PLESK_TLS_SHA256` | (tùy chọn) vân tay chứng chỉ tự ký |
| `ESC_PANEL_PLESK_ALLOW_HTTP=1` | (không khuyến nghị) cho phép HTTP |

## 8. Chưa biết / cần kiểm chứng với Plesk thật

Tên trường của REST v2 khác nhau giữa các phiên bản (chủ sở hữu domain, tên gói, trạng thái). Bộ đọc chấp nhận nhiều dạng (`owner_client.id`, `plan.name`, …) và báo "Bỏ qua: owner không phải khách đã nhập" khi không khớp. **Lần Xem trước đầu tiên trên Plesk thật là phép thử**; nếu nhiều thuê bao bị bỏ qua, gửi lại danh sách trường (không kèm dữ liệu khách) để chỉnh bộ đọc.
