# Nhật ký web (IIS access log) cho khách hàng

Tab **Nhật ký** trong trang "Thống kê & Nhật ký" đọc log truy cập IIS của từng website. Chỉ đọc, không cần migration.

## Cách hoạt động

- Panel xếp một thao tác vào hàng đợi `website_file_operations` với kind `logs-list` hoặc `logs-read`, nên dùng đúng cơ chế xác thực/phiên/thành viên tenant/quyền website như File Manager. Agent cũ (không gửi `X-ESC-File-Operations: 2|3`) không nhận các kind này.
- Agent (`WebLogAction`) tự suy ra thư mục log từ cấu hình IIS của website (`<LogFile.Directory>\W3SVC<id>`); khách hàng chỉ gửi **tên file** (`u_ex261225.log`, khớp mẫu `u_ex|u_in|u_nc` + 6–10 chữ số + `.log`) và **khoảng byte**. Không nhận đường dẫn, không đi qua reparse point (thư mục và file), chỉ mở file nằm trực tiếp trong thư mục đó, mở với `FileShare.ReadWrite|Delete` vì IIS đang ghi file của ngày.
- Giới hạn: mỗi trang tối đa 128 KB, luôn cắt theo dòng; danh sách tối đa 200 file mới nhất; ký tự điều khiển được thay bằng `?`; tối đa 10 yêu cầu chờ mỗi website (409 khi vượt); kết quả hoàn tất xóa sau 10 phút, yêu cầu không ai nhận xóa sau 5 phút.
- Phân trang: `tail` (trang mới nhất), `before:N` (cũ hơn, kết thúc tại byte N), `from:N` (mới hơn, bắt đầu tại byte N).

## API (tenant isolation)

| Yêu cầu | Ý nghĩa |
|---|---|
| `POST /api/v1/tenants/{tenant}/websites/{site}/logs` `{}` | 202 `{operationId}`: xếp danh sách file log |
| `POST …/logs` `{name, range?}` | 202: xếp đọc một trang của file `name` |
| `GET …/logs/{operationId}` | `{state, errorCode, contentBase64}` (JSON UTF-8 Base64); chỉ trả thao tác log của đúng website đó |

400 tên/khoảng không hợp lệ, 401 chưa đăng nhập, 403 không thuộc tenant, 404 không có website/thao tác, 409 quá nhiều yêu cầu chờ. Việc đọc được ghi nhật ký `website.logs.read`. Phiên login-as dùng đúng quyền của khách hàng nên cũng chỉ xem được log của khách hàng đó.

## Chưa làm

- Log lỗi HTTPERR (dùng chung toàn máy chủ, không tách theo website) và tải log về.
- Log FTP/SFTP và log ứng dụng PHP.
