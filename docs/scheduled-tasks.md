# Tác vụ định kỳ (Scheduled Tasks) kiểu Plesk

Trang **Tác vụ định kỳ** trong giao diện khách hàng quản lý các tác vụ của một website. Engine không đổi: Agent đăng ký mỗi tác vụ
vào Windows Task Scheduler (thư mục `ESC Hosting Panel`) dưới tài khoản Windows cục bộ riêng của website, không bao giờ chạy bằng
LocalSystem và **không có lệnh tùy ý**. Chỉ có hai loại tác vụ:

| Loại | Thực thi |
| --- | --- |
| HTTP GET | `curl.exe` gọi `http://127.0.0.1:<port><đường dẫn>` với header Host của website (timeout 30 giây) |
| Tệp PHP | PHP CLI của phiên bản website chạy một tệp `.php` nằm trong thư mục website |

Giới hạn số tác vụ theo gói (`max_scheduled_tasks_per_site`, cộng add-on) và cô lập tenant vẫn do `AuthorizeSiteAsync` và `MariaDbHostingQuota`
kiểm tra như trước. Mọi thay đổi đều ghi audit (`website.task.create|update|delete|run|refresh`).

## Giao diện

Bảng: tên và đích, loại, lịch (mô tả + dạng cron), lần chạy cuối, kết quả, bật/tắt. Thanh công cụ: Thêm tác vụ, Chạy ngay, Bật, Tắt, Xóa,
Làm mới trạng thái, Tải lại. Bấm tên để sửa, bấm **Nhật ký** để xem lịch sử chạy. Hộp thêm/sửa có bộ chọn lịch (mỗi N phút, hàng giờ, hàng ngày,
hàng tuần, hàng tháng) hoặc ô nhập cron, và tùy chọn gửi email khi tác vụ lỗi.

## Lịch được hỗ trợ

Giờ là **giờ của máy chủ Windows** (Agent tạo trigger theo đồng hồ máy chủ). Tối thiểu mỗi 5 phút.

| Kiểu lưu | Giá trị | Cron tương đương |
| --- | --- | --- |
| `interval` | số phút 5–1440 | `*/N * * * *`, `0 */H * * *` |
| `hourly` | phút 0–59 | `M * * * *` |
| `daily` | `HH:mm` | `M H * * *` |
| `weekly` (cần cờ) | `D HH:mm`, D = 0 (Chủ nhật)–6 | `M H * * D` |
| `monthly` (cần cờ) | `D HH:mm`, D = 1–28 | `M H D * *` |

Biểu thức cron khác (danh sách, khoảng, tháng cụ thể, mỗi phút) bị từ chối với thông báo rõ ràng, vì Task Scheduler của Agent không đăng ký được.

## Cờ `ESC_PANEL_TASK_MANAGER` (mặc định TẮT)

Sửa, xóa, bật/tắt và lưu cấu hình thông báo chỉ dùng hàng đợi `syncTasks` đã có nên **không** nằm sau cờ. Cờ chỉ bật phần thay đổi hành vi thực thi
trên Agent; khi tắt, các nút/kiểu đó không hiện và API trả 404:

- lịch hàng tuần / hàng tháng (Agent tạo trigger loại 3 và 4);
- **Chạy ngay** (`POST .../scheduled-tasks/{id}/run`, thao tác Agent `runTask`);
- **Làm mới trạng thái** (`POST .../scheduled-tasks/refresh`, thao tác `pollTasks`): Agent đọc `LastRunTime`/`LastTaskResult` từ Task Scheduler và báo về
  `POST /agent/v1/website-operations/{id}/task-runs` (cần lease hợp lệ của đúng server);
- nhật ký chạy (`GET .../{id}/runs`, giữ tối đa 200 lần mỗi tác vụ) và email khi lỗi (qua cấu hình SMTP của panel, mỗi lần chạy lỗi gửi một lần).

Agent vẫn cần cổng lab `ESC_AGENT_LAB_SCHEDULED_TASKS` như trước; mã mới nằm trong cùng cổng đó.

## Còn thiếu so với Plesk

- Không lưu nội dung đầu ra (stdout) của tác vụ: Task Scheduler không giữ, và chạy qua shell để bắt đầu ra là thay đổi mô hình bảo mật. Panel chỉ ghi thời điểm và mã kết quả.
- Không có lệnh tùy ý hay script ngoài thư mục website (giữ nguyên giới hạn bảo mật).
- Trạng thái chạy theo lịch chỉ được cập nhật khi bấm **Làm mới trạng thái** (chưa có vòng thăm dò định kỳ).
- Phần Agent (trigger tuần/tháng, `runTask`, `pollTasks`) biên dịch được nhưng **chưa thử trên Windows thật**; cần thử trên máy lab trước khi bật cờ.
