# Tải tệp lên tối đa 1 GiB (File Manager)

Giới hạn tải lên của File Manager là **1 GiB** (1.073.741.824 byte). Tải xuống, sao chép, nén và giải nén ZIP **không đổi** (xem cuối trang).

## Cách hoạt động

Tệp ≤ 1 MiB vẫn đi theo đường cũ (Base64 trong hàng đợi MariaDB). Tệp lớn hơn đi theo đường mới, không đi qua cơ sở dữ liệu:

1. Trình duyệt tạo phiên tải lên (`POST …/files/uploads`). Panel kiểm tra tenant, quyền, đường dẫn an toàn, hạn mức đĩa của gói và dung lượng trống, rồi cấp một *vé tải lên* riêng cho phiên này.
2. Trình duyệt chia tệp thành các phần 4 MiB, mỗi phần kèm SHA-256 (`PUT …/chunks/{n}`, tối đa 3 phần song song, tự thử lại). Phần lỗi hoặc sai checksum bị từ chối; phần đã nhận được ghi nhận nên có thể tiếp tục khi mất mạng.
3. Khi đủ phần, Panel tính SHA-256 của cả tệp và xếp một thao tác `upload` vào hàng đợi (chỉ chứa đường dẫn, kích thước và SHA-256).
4. Windows Agent nhận thao tác, tải tệp về dưới dạng luồng, kiểm tra đúng kích thước và SHA-256 khi ghi vào tệp tạm trong Document Root, rồi đổi tên sang tên đích. **Không ghi đè** tệp đã có; kiểm tra tên trùng được thực hiện trước khi tải để không tốn băng thông.
5. Panel xóa tệp tạm của phiên khi thao tác xong, bị hủy hoặc quá hạn (24 giờ).

Phiên đăng nhập của Panel chỉ sống 10 phút nên mỗi lần tải lên có vé riêng (lưu dạng băm). Vé chỉ dùng được cho đúng tải lên đó, hết hạn cùng phiên tải lên, và mất hiệu lực khi người dùng đăng xuất/bị thu hồi phiên hoặc tài khoản bị vô hiệu.

Agent gia hạn lease của thao tác mỗi 30 giây khi đang truyền (lease gốc chỉ 2 phút). Agent ngừng gia hạn thì lease hết hạn như cũ.

## Cấu hình bắt buộc trên máy chủ Panel

Đặt cho dịch vụ API (cùng nơi đặt các biến `ESC_PANEL_*` khác) rồi khởi động lại dịch vụ:

| Biến | Ý nghĩa |
| --- | --- |
| `ESC_PANEL_UPLOAD_STAGING_ROOT` | **Bắt buộc.** Đường dẫn tuyệt đối tới thư mục tạm, ví dụ `D:\esc-panel\upload-staging`. Thư mục phải nằm trên ổ có ít nhất vài chục GiB trống, tài khoản chạy dịch vụ API có quyền ghi/xóa, không là reparse point/junction. Chưa đặt thì tải tệp > 1 MiB báo lỗi `upload_staging_unavailable`; tệp nhỏ vẫn chạy. |
| `ESC_PANEL_UPLOAD_STAGING_MAX_BYTES` | Tùy chọn. Tổng dung lượng tối đa của các lần tải lên đang chờ, mặc định 20 GiB (không nhỏ hơn 1 GiB). |

Panel còn giữ lại 2 GiB trống trên ổ chứa thư mục tạm; không đủ thì báo `upload_staging_full`. Mỗi website tối đa 3 phiên tải lên đồng thời.

Nên loại thư mục này khỏi quét antivirus thời gian thực và khỏi backup.

## Cấu hình KHÔNG phải đổi

* **IIS / Kestrel:** mỗi yêu cầu chỉ chứa một phần 4 MiB nên nằm dưới `maxAllowedContentLength` mặc định của IIS (30.000.000 byte). Kestrel vẫn giữ giới hạn thân yêu cầu 64 KB cho mọi route; riêng route `…/chunks/{n}` được nâng đúng 4 MiB. Nếu phía trước Panel có reverse proxy/ARR, chỉ cần timeout ≥ 60 giây cho mỗi yêu cầu (đường truyền chậm 1 Mbps cần ~35 giây cho một phần).
* **MariaDB:** không cần chỉnh `max_allowed_packet`; DB chỉ lưu metadata. Migration `047_chunked_file_uploads.sql` thêm hai bảng và cột `upload_id`.
* Agent không mở thêm cổng nào; vẫn kết nối mTLS tới Panel như cũ.

## Thứ tự triển khai

1. Áp dụng migration `047` (công cụ migration hiện có) và cập nhật API cùng giao diện web, đặt `ESC_PANEL_UPLOAD_STAGING_ROOT`.
2. Cập nhật Windows Agent trên từng máy chủ. Agent cũ không nhận thao tác tải lên lớn (chúng nằm chờ trong hàng đợi) nhưng vẫn làm các thao tác khác bình thường.

## Giới hạn còn lại (cố ý chưa đổi)

* **Tải xuống** trong panel vẫn ≤ 1 MiB (kết quả đọc đi qua DB). Tệp lớn lấy bằng SFTP/FTPS hoặc Backup Export.
* **Sao chép** thư mục/tệp ≤ 16 MiB, **nén ZIP** ≤ 17 MiB, **giải nén** tổng dữ liệu ≤ 16 MiB. Vì vậy tệp ZIP lớn tải lên được nhưng chưa giải nén được trong panel. Các giới hạn này chống ZIP bomb và dùng đường nội bộ riêng; nâng chúng cần thiết kế streaming riêng.
* Tiếp tục tải sau khi tải lại trang chưa có trên giao diện (API đã hỗ trợ: `GET …/uploads/{id}` trả các phần đã nhận).
