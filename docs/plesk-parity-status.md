# Plesk parity status

Cập nhật: 2026-12-25. Nguồn so sánh: báo cáo "Khoảng trống chức năng: Plesk so với ESC Panel" (rà soát chỉ đọc Plesk Obsidian 18.0.82) đối chiếu với nhánh `development/esc-hosting-panel-3646e95` (đến PR 53) và các PR đang mở (54 phiên đăng nhập, 55 công tắc MFA tạm thời, luồng sao lưu).

Cách đọc: **Xong** = có trong nhánh nền, không bị khóa. **Một phần** = có nhưng thiếu nhánh con. **Thiếu** = chưa có. **Bỏ qua có chủ đích** = anh đã quyết định chưa làm. **Chờ quyết định** = cần anh chọn hướng trước khi làm. "Xong" nghĩa là mã có và có kiểm thử tự động; phần chạm Windows Agent chưa được thử trên máy chủ thật trừ khi ghi khác.

## Tóm tắt

- Mười việc ưu tiên của báo cáo ban đầu: 1 (liên hệ), 2 (login-as), 3 (xóa thuê bao, cờ TẮT mặc định), 5 (gói đại lý), 6 (đổi chủ thuê bao, đã bật), 7 (bộ lọc thuê bao), 8 (tên miền hàng loạt) đã xong. Việc 4 (xóa đại lý) bỏ qua có chủ đích đến khi anh duyệt `docs/reseller-removal.md`. Việc 9 (DNS, thư) và 10 (add-on) còn lại.
- Còn thiếu thật sự: thư mục bảo vệ bằng mật khẩu và chống hotlink (cần Agent ghi IIS), bộ lọc nâng cao ở danh sách khách, gỡ khách hàng, WordPress Toolkit. Đã có PR draft: người dùng phụ (72), nhắc hết hạn gói (71), gợi ý bản ghi DNS (73). Cập nhật 2026-12-25 sau PR 70.
- DNS và thư đã được anh chọn là dịch vụ bên ngoài (panel chỉ hiển thị bản ghi cần tạo và kiểm tra chỉ đọc).
- Phần làm trong đợt này: danh sách IP được phép cho admin (cờ TẮT mặc định) và kiểm tra DNS chỉ đọc cho tên miền (xem mục "Đã làm trong đợt này").

## 1. Khách hàng

| Hạng mục | Trạng thái | Ghi chú |
| --- | --- | --- |
| Thanh công cụ: thêm, chuyển đổi sang đại lý, di chuyển đến, đặt trạng thái | Xong | PR 34, 35, 37 |
| Thông tin liên hệ (tên, email, công ty, điện thoại, địa chỉ, mô tả quản trị) | Xong | PR 44, migration 050 |
| Đăng nhập là khách hàng, banner, nhật ký | Xong | PR 44/47 (migration 051); MFA tạm thời PR 55 |
| Gỡ bỏ khách hàng | Có PR nháp, cờ TẮT | `ESC_PANEL_CUSTOMER_REMOVAL`; từng khách một, gõ lại tên, mã MFA, xóa chậm không sao lưu; `docs/customer-removal.md` |
| Kích hoạt tài khoản bằng email | Bỏ qua có chủ đích | Anh chọn không làm |
| Bộ lọc nâng cao ở danh sách khách hàng | Xong (PR nháp) | Trạng thái, nhà cung cấp, có/chưa có thuê bao, khoảng ngày thiết đặt; lọc phía trình duyệt, không đổi API |
| Tạo khách mà không tạo thuê bao | Thiếu | Ưu tiên thấp |
| Người dùng phụ của khách (tab Người dùng) | Có PR draft | PR 72: hai mức "Chỉ xem" và "Quản lý", chỉ chủ tài khoản quản lý, tối đa 10; `docs/customer-sub-users.md` |

## 2. Đại lý

| Hạng mục | Trạng thái | Ghi chú |
| --- | --- | --- |
| Thêm, đình chỉ/kích hoạt, chuyển đổi sang khách hàng | Xong | PR 36/37 |
| Thông tin liên hệ đại lý | Xong | Dùng chung hồ sơ liên hệ |
| Gói dịch vụ đại lý: giới hạn, quyền, chính sách vượt định mức, gán có xem trước | Xong | PR 51/52, migrations 053-054 |
| Giới hạn số website theo gói đại lý | Xong | PR 45/47 |
| Gỡ bỏ đại lý | Bỏ qua có chủ đích | Chờ anh duyệt `docs/reseller-removal.md` |
| Đăng nhập là đại lý | Xong | Cùng cơ chế login-as |

## 3. Tên miền

| Hạng mục | Trạng thái | Ghi chú |
| --- | --- | --- |
| Thêm miền, tên miền phụ, bí danh | Xong | Chỉ giữ chỗ trong panel; binding IIS qua Agent |
| Trạng thái, bộ lọc, đặt trạng thái hàng loạt | Xong | PR 45/47 |
| Gỡ bỏ miền phụ và bí danh hàng loạt | Xong | Miền chính gỡ cùng website |
| Cảnh báo "DNS cần chú ý" | Một phần | Kiểm tra DNS chỉ đọc cho admin (PR 58, đã gộp); khách xem bản ghi cần tạo (PR 73, draft) |
| Quản lý bản ghi DNS (vùng, bản ghi, mẫu) | Bỏ qua có chủ đích | Anh chọn DNS ở nhà cung cấp ngoài: panel chỉ hiển thị bản ghi cần tạo và kiểm tra chỉ đọc |

## 4. Thuê bao

| Hạng mục | Trạng thái | Ghi chú |
| --- | --- | --- |
| Thêm thuê bao, đổi gói hàng loạt, đặt trạng thái | Xong | PR 33/37 |
| Bộ lọc nâng cao (gói, trạng thái, vượt định mức, nhà cung cấp, người đăng ký, mô tả) | Xong | PR 44 |
| Gỡ bỏ thuê bao (không sao lưu, xóa chậm theo lịch) | Xong, cờ TẮT | Bật bằng env trên production sau khi anh duyệt |
| Đổi chủ sở hữu thuê bao | Xong, đã bật | `ESC_PANEL_SUBSCRIPTION_OWNER_CHANGE=1` |
| Thuê bao "tùy biến" và khóa đồng bộ | Bỏ qua có chủ đích | Thuê bao luôn bám gói |
| Cách tạo web (Sitejet, AI, WordPress, Node.js, Laravel) | Một phần | Chỉ trang trống và GitHub hoạt động |

## 5. Gói dịch vụ

| Hạng mục | Trạng thái | Ghi chú |
| --- | --- | --- |
| Ba tab, thêm, sao chép, tải lại, cột nhà cung cấp | Xong | PR 32/37 |
| 12 hạn mức và 3 quyền (PHP, ASP.NET, SSL) | Xong | |
| Gỡ bỏ gói | Một phần | Dùng "ngừng cấp gói"; không xóa cứng |
| Ngày hết hạn gói và nhắc trước hạn | Có PR draft | PR 71: nhắc 30/14/7/1 ngày trong Alert Center và cảnh báo cho khách, chỉ trong panel (không email); `docs/plan-expiry.md` |
| Chính sách vượt định mức cho gói hosting | Thiếu | Gói đại lý đã có; ưu tiên thấp |
| Dịch vụ bổ sung (add-on) | PR nháp 75 (cờ `ESC_PANEL_ADDONS`, TẮT) | Chỉ cơ sở dữ liệu: danh mục + gán cho thuê bao, cộng vào hạn mức gói; không đụng Agent/IIS. Xem `docs/addons.md` |
| Phiên bản PHP/.NET ở mức gói | Một phần | Chọn theo từng website (runtime), chưa mặc định theo gói |
| Thư, DNS, nhật ký xoay vòng theo gói | Bỏ qua có chủ đích | DNS và thư là ngoài; nhật ký xoay vòng vẫn thiếu, ưu tiên thấp |

## 6. Công cụ trong thuê bao và menu khách hàng

| Hạng mục | Trạng thái | Ghi chú |
| --- | --- | --- |
| Menu khách hàng phẳng kiểu Plesk | Xong | `docs/customer-menu.md` |
| Tệp (trình quản lý, tải khối lớn) | Xong | |
| Cơ sở dữ liệu, FTP/SFTP, Sao lưu và Phục hồi | Xong | Luồng sao lưu mới đang ở thread riêng |
| SSL/TLS (ACME, gia hạn tự động) | Xong, tính năng mới cờ TẮT | PR 70: tổng quan chứng chỉ cho admin, chuyển hướng HTTPS, cảnh báo hết hạn 30/14/7/1 ngày, chuyển ACME staging/production có chặn giới hạn, khách tải chứng chỉ riêng (PFX/PEM). Wildcard mới có thiết kế. Chi tiết `docs/ssl.md`; chưa thử trên IIS thật |
| Chọn phiên bản PHP/.NET, CPU, RAM theo website | Xong | Cài đặt hosting theo website (migration 016, 018) |
| Tác vụ định kỳ | Xong | Hành động giới hạn (`httpGet` và các loại Agent hỗ trợ), giờ UTC |
| Thống kê và Nhật ký truy cập IIS | Xong | PR 45/47 |
| Redirect, trang lỗi, tường lửa website, GitHub deploy | Xong | Lợi thế so với Plesk |
| Trang Tài khoản: đã dùng / hạn mức | Xong | Chỉ đọc |
| Thư mục bảo vệ bằng mật khẩu, chống hotlink | Thiếu | Cần hành động Agent ghi cấu hình IIS và tạo người dùng Windows: rủi ro, phải cờ TẮT và thử trên máy lab. Chưa làm mã. Đã viết thiết kế (PR nháp 76, `docs/password-protected-directories.md`), chờ anh duyệt phương án A/B và máy lab IIS. Chống hotlink chưa có thiết kế |
| DNS của miền | Bỏ qua có chủ đích | DNS ngoài; xem hàng "Quản lý bản ghi DNS" |
| Thư (hòm thư, chuyển tiếp, danh sách thư) | Bỏ qua có chủ đích | Thư ở nhà cung cấp ngoài; panel không gợi ý MX/SPF |
| WordPress Toolkit, SEO, Node.js, Laravel | Thiếu | Ưu tiên thấp đến trung bình |
| Người dùng phụ | Có PR draft | Xem PR 72 |

## 7. Quản lý máy chủ

| Hạng mục | Trạng thái | Ghi chú |
| --- | --- | --- |
| Tổng quan, dịch vụ (điều khiển có kiểm soát, cờ TẮT), tác vụ, nhật ký, thông báo | Xong | PR 47-53, migration 056 |
| Phiên, MFA, thiết bị tin cậy, thời gian phiên | Xong | PR 54 giữ phiên khi tải lại trang |
| Trung tâm cảnh báo, email cảnh báo (SMTP tùy chọn) | Xong | |
| Danh sách IP được phép cho admin | Đã làm trong đợt này | Xem dưới; cờ TẮT mặc định |
| Công cụ & Cài đặt dạng nhóm | Xong | `ToolsHub` |
| Nhập từ Plesk (bước 1, chỉ đọc) | Xong | PR 48, cờ TẮT |
| Khởi động lại hoặc tắt máy chủ, trang cập nhật panel | Bỏ qua có chủ đích | Nguy hiểm, làm sau |
| Thông báo hàng loạt cho khách | Có PR nháp, cờ TẮT | `ESC_PANEL_BULK_NOTICE`; gửi email văn bản thuần tới khách đã chọn hoặc tất cả, gõ lại số người nhận, MFA; `docs/customer-notices.md` |
| Chứng chỉ SSL cho chính panel | Thiếu | Ưu tiên thấp |

## Đã làm trong đợt này

1. **Danh sách IP được phép cho admin** (`ESC_PANEL_ADMIN_IP_ALLOWLIST`). TẮT khi biến không có. Khi bật, mọi yêu cầu `/api/v1/admin/*` từ địa chỉ ngoài danh sách bị từ chối 403 và ghi nhật ký; đăng nhập khách hàng và API khách không bị ảnh hưởng. Danh sách đặt trong env (không đặt trong giao diện) để không thể tự khóa mình từ giao diện: sửa env và khởi động lại dịch vụ là khôi phục được. Trang Công cụ hiển thị trạng thái chỉ đọc. Chưa thử sau reverse proxy thật: panel hiện đọc địa chỉ kết nối trực tiếp.
2. **Kiểm tra DNS chỉ đọc cho tên miền**. Admin bấm "Kiểm tra DNS" trên dòng tên miền: panel phân giải A/AAAA, so với `ESC_PANEL_DNS_EXPECTED_IPS` nếu có. Không ghi gì vào DNS.

## Chờ anh quyết định

- **DNS** và **Thư**: đã quyết định dùng nhà cung cấp ngoài; không còn chờ quyết định.

## Làm mới 2026-12-26 (sau PR 87)

Đối chiếu lại với nhánh nền sau PR 77-87 (người dùng phụ, nhắc hết hạn gói, add-on, thư mục bảo vệ, SSL thật, FTP nhiều tài khoản, quên mật khẩu qua email, đăng nhập là khi MFA ẩn). Chưa xem lại Plesk thật trong lần này (trình duyệt chỉ vào được màn hình đăng nhập có lỗi chứng chỉ); danh sách dưới đây dựa trên báo cáo Plesk 18.0.82 trước đó.

Khoảng trống còn lại, theo ưu tiên:

1. **Cao**: gỡ bỏ khách hàng (nút còn khóa; nên dùng lại luồng xóa thuê bao chậm); thông báo hàng loạt cho khách (cần SMTP đã có); chống hotlink (cần Agent ghi IIS, cờ TẮT).
2. **Trung bình**: tạo khách mà không tạo thuê bao; chính sách vượt định mức cho gói hosting; xoay vòng nhật ký theo gói; WordPress Toolkit (cài, cập nhật, quét); chứng chỉ SSL cho chính panel; wildcard SSL (có thiết kế).
3. **Thấp**: cách tạo web Node.js/Laravel; SEO toolkit; khởi động lại máy chủ, trang cập nhật panel (nguy hiểm).
4. **Đã xong trong đợt này**: bộ lọc nâng cao danh sách khách hàng.
