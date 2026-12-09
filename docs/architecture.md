# Kiến trúc và giới hạn alpha

Mục tiêu: browser → API trung tâm → MariaDB jobs/audit → agent theo hệ điều hành. Hợp đồng job hiện mang tenant, server, platform, version, trạng thái và lease; chưa có Linux agent hay tích hợp member.esc.vn. Hệ thống billing tương lai cần identity riêng, quyền theo tenant, idempotency và trạng thái job bất đồng bộ.

Các endpoint người dùng thử nghiệm mặc định tắt, chỉ trên loopback: đăng nhập JWT ngắn hạn, nạp vai trò/tenant từ MariaDB mỗi lần, tạo/xem job theo quyền. Các thao tác tạo job và audit cùng giao dịch; lease hết hạn không tự replay. Không có bảo vệ đăng nhập phân tán, MFA, thu hồi JWT riêng lẻ, quản lý khóa hay TLS người dùng production.

Kênh agent mTLS thử nghiệm chỉ cho localhost và database test cố định. Server ánh xạ SHA-256 certificate đã đăng ký sang server ID, từ chối server đã tắt và gán lease; client test không thực thi IIS. Certificate chain/EKU/pin được kiểm tra nhưng revocation chưa được triển khai. Chưa có enrollment/rotation, chính sách thu hồi, transport từ xa hay lưu khóa production.

Các bước tạo pool, thư mục NTFS và site IIS ở trạng thái dừng đã được viết, build nhưng chưa chạy trên IIS và chưa nối worker. Rollback trong bộ điều phối dựa vào bù trừ; commit không rõ kết quả, ACL đổi, thư mục không rỗng hoặc lỗi bù trừ dẫn tới kiểm tra thủ công. Chưa có journal bền vững hoặc khôi phục sau crash. Quyền tenant trên IIS và NTFS chưa được xác minh thực tế.

SQL Server có kế hoạch và adapter lab chưa được nối hoặc chạy trên SQL Server; chưa có quản lý secret hoặc rollback tự động. Installer chỉ đóng gói và có script agent lab chưa thử trên VM. Trước production cần kiểm thử IIS, SQL Server và Windows Service trên từng Windows Server mục tiêu, rà soát threat model, ACL/đường dẫn/reparse/race, nguồn danh tính, mTLS và revocation, TLS người dùng, audit bền vững, cơ chế rollback/khôi phục, backup, nâng cấp và giám sát.
