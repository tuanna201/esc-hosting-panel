# Thiết kế: thư mục có mật khẩu (password-protected directories)

Trạng thái: **phương án B đã được duyệt và xây (PR nháp, migration 066, cờ mặc định TẮT).** Xem mục "Cách đã xây" ở cuối.

Plesk cho khách đặt mật khẩu cho một thư mục con của website và quản lý danh sách người dùng truy cập. Trên IIS có hai cách, khác nhau rất nhiều về rủi ro.

## Phương án A — Basic Authentication của IIS + tài khoản Windows (giống Plesk)
- Mỗi "người dùng thư mục" là một **tài khoản Windows cục bộ** trên máy chủ; thư mục tắt Anonymous, bật Basic, rồi cấp quyền (`authorization` trong `web.config`) cho các tài khoản đó.
- Tác động lên Windows/IIS: tạo/xóa tài khoản trên máy chủ, phụ thuộc tính năng IIS "Basic Authentication" (chưa chắc đã cài), bật Basic ở mức site/thư mục (mật khẩu đi dạng base64, **bắt buộc HTTPS**), thay đổi `web.config` của khách (có thể xung đột với `web.config` của ứng dụng), giới hạn số tài khoản cục bộ, dọn tài khoản mồ côi khi gỡ website/thuê bao, chính sách mật khẩu Windows, đăng nhập tương tác (phải chặn quyền "log on locally"/RDP cho các tài khoản này).
- Ưu: giống Plesk, IIS tự xử lý. Nhược: rủi ro bảo mật cao nhất, ảnh hưởng toàn máy chủ, khó hoàn tác sạch.

## Phương án B (khuyến nghị) — xác thực do panel quản lý, không dùng tài khoản Windows
- Danh sách người dùng + băm mật khẩu (PBKDF2/Argon2, không lưu mật khẩu rõ) nằm trong **cơ sở dữ liệu panel**, tách theo tenant.
- Agent ghi vào thư mục một tệp cấu hình do panel sinh ra (không sửa `web.config` của khách) và một module/handler IIS nhỏ chạy trong pool của chính website đó để kiểm tra Basic → tra băm; hoặc dùng `web.config` do panel quản lý trong một khối được đánh dấu rõ (chỉ chèn/gỡ đúng khối đó).
- Không tạo tài khoản Windows, không đổi cấu hình toàn máy chủ; gỡ = xóa khối/tệp + dòng DB.
- Nhược: cần viết/ship thành phần IIS (chưa có trong dự án) và kiểm thử kỹ trên IIS thật.

Khuyến nghị: **B**, vì không động tới tài khoản Windows và hoàn tác gọn.

## Quy tắc chung
- Tính năng mặc định **TẮT**: `ESC_PANEL_PROTECTED_DIRS=1` (API) và `ESC_AGENT_PROTECTED_DIRS=1` (Agent); cả hai đều phải bật.
- Bắt buộc website đã có HTTPS hợp lệ mới cho bật bảo vệ (không gửi Basic qua HTTP thường).
- Đường dẫn thư mục: tương đối trong thư mục gốc website, chuẩn hóa, chặn `..`, ký tự đặc biệt, thư mục hệ thống, liên kết/junction; không bao giờ ngoài `wwwroot` của website.
- Tenant isolation: mọi thao tác theo `tenantId` + `siteId` như các tính năng khác; không hiện trường Tenant ở giao diện.
- Tên người dùng 3–32 ký tự an toàn; mật khẩu sinh tự động hoặc tự đặt qua form (không ghi log, không lưu rõ); giới hạn 20 thư mục/website, 50 người dùng/thư mục.
- Thao tác qua hàng đợi `website_operations` (một thao tác hoạt động mỗi website), kiểm tra lại quyền trước khi chạy, có audit (`protecteddir.create|update|remove|user.add|user.remove`).
- Giao diện (khách): trang "Thư mục có mật khẩu" trong công cụ website; admin chỉ xem.

## Hoàn tác (rollback)
1. Tắt `ESC_PANEL_PROTECTED_DIRS` → API trả 501, giao diện ẩn.
2. Tắt `ESC_AGENT_PROTECTED_DIRS` → Agent không chạy thao tác mới.
3. Tác vụ "gỡ bảo vệ" của từng thư mục: xóa khối cấu hình/tệp do panel sinh, khôi phục `web.config` từ bản sao lưu được chụp trước khi sửa (phương án B chỉ gỡ đúng khối đã chèn).
4. Phương án A: thêm bước xóa tài khoản Windows do panel tạo (đánh dấu tiền tố `escpd_` để chỉ xóa đúng tài khoản của panel).
5. Dữ liệu DB giữ nguyên để bật lại, hoặc có lệnh xóa hẳn khi gỡ website.

## Kế hoạch thử trên máy lab (chưa chạy ở production)
Máy Windows Server lab có IIS, tách riêng, không phải WIN-0Q5QR68JPUG:
1. Cài đặt tính năng cần thiết; tạo website thử có HTTPS tự ký.
2. Bật bảo vệ thư mục: yêu cầu không mật khẩu → 401; sai mật khẩu → 401; đúng → 200; thư mục khác vẫn mở.
3. Thử `web.config` của khách có sẵn cấu hình xác thực/URL Rewrite: chỉ khối của panel thay đổi, sau gỡ bảo vệ tệp giống hệt ban đầu (so băm).
4. Thử đường dẫn độc hại (`..`, UNC, junction, tên thiết bị, Unicode lạ): bị từ chối.
5. Thử hai website cùng tên người dùng: không dùng chung/không lộ.
6. Gỡ website/thuê bao: không còn tài khoản/tệp mồ côi (A: không còn tài khoản `escpd_*`).
7. Tắt cờ giữa chừng: thao tác đang chờ không chạy; thư mục đã bảo vệ vẫn được bảo vệ (không tự mở ra).
8. Đo ảnh hưởng hiệu năng (độ trễ mỗi yêu cầu) với 50 người dùng.

## Việc cần chủ dự án quyết định
- Chọn phương án A (giống Plesk, rủi ro cao) hay B (khuyến nghị).
- Có máy lab IIS để thử không (chưa thử được trong môi trường hiện tại).
- Số thư mục/người dùng tối đa mong muốn.


## Cách đã xây (phương án B)
- **Cờ**: `ESC_PANEL_PROTECTED_DIRS=1` (API, nếu tắt thì API trả 501 và giao diện báo chưa bật) và `ESC_AGENT_PROTECTED_DIRS=1` (Agent). Chưa bật ở production.
- **CSDL (migration 066)**: `website_protected_dirs` (thư mục, tiêu đề hộp đăng nhập) và `website_protected_dir_users` (tên + băm PBKDF2-SHA256 210.000 vòng, muối ngẫu nhiên). Không lưu, không ghi log, không trả lại mật khẩu. Tối đa 20 thư mục/website, 50 người dùng/thư mục.
- **API** (`/api/v1/tenants/{t}/websites/{s}/protected-dirs`): GET, POST, PATCH `{dirId}` (đổi tiêu đề), DELETE `{dirId}`, POST `{dirId}/users` (thêm hoặc đổi mật khẩu), DELETE `{dirId}/users/{userId}`. Kiểm tra tenant/website trong cùng transaction; cho tạo thư mục chỉ khi website có chứng chỉ SSL đã cấp còn hạn. Audit `protecteddir.create|update|remove|user.add|user.password|user.remove`. Thao tác đi qua `website_operations` loại `syncDirAuth` (gộp các thay đổi đang chờ).
- **Thư mục không có người dùng vẫn bị khóa với mọi người** (bảo vệ không bao giờ tự nới lỏng).
- **Agent** (`ProtectedDirectoriesAction`): ghi tệp người dùng `%ProgramData%\ESC\ProtectedDirs\{pool}.json` (chỉ SYSTEM, Administrators và pool của website đọc được), đặt pool sang .NET Framework 4 tích hợp, đăng ký module IIS `EscProtectedDirs` **chỉ cho website đó** trong `applicationHost.config` (không đụng `web.config` của khách). Thứ tự: ghi tệp trước rồi đăng ký module; gỡ module trước rồi xóa tệp. Site ASP.NET Core bị từ chối (chế độ in-process cần pool không managed). Khi website bị gỡ, Agent tự gỡ module và xóa tệp. `applySettings` giữ pool v4.0 nếu website đang có thư mục bảo vệ.
- **Module IIS** (`src/IisModule`, `Esc.ProtectedDirs.dll`, .NET Framework 4.8, ký tên mạnh, cài vào GAC lần đầu bởi Agent, đi kèm thư mục Agent): quyết định theo **đường dẫn vật lý** sau khi mở rộng tên 8.3 và bỏ dấu chấm/khoảng trắng cuối, nên `PRIVAT~1`, `private.`, chữ hoa/thường, `::$DATA` không vượt qua được. Chỉ chấp nhận qua HTTPS (HTTP bị chuyển 301 sang HTTPS). Thư mục lồng nhau dùng danh sách người dùng của thư mục sâu nhất. Chống dò mật khẩu: 10 lần sai trong 5 phút từ một IP thì trả 429. Thiếu hoặc hỏng tệp người dùng thì cả website trả 503 (đóng an toàn). Xác thực đúng được nhớ 5 phút trong bộ nhớ (khóa HMAC, không giữ mật khẩu).
- **Giao diện**: trang "Thư mục có mật khẩu" trong công cụ website (khách hàng và quản trị), có nút tạo mật khẩu ngẫu nhiên.
- **Triển khai**: bản Agent phải có `Esc.ProtectedDirs.dll` cạnh tệp chạy (tự có khi sao chép toàn bộ thư mục build Agent). Nâng cấp module sau này cần tăng version assembly (GAC từ chối thay bản khác cùng version).
- **Giới hạn**: chưa có UI cho admin xem tách riêng; module chỉ bảo vệ website dùng pool .NET 4 (Agent tự chuyển pool); thư mục phải là đường dẫn chữ/số/`-_. ` ASCII.
