# Kiểm thử trên Windows Server VM bỏ đi

Chỉ thực hiện trên VM riêng có snapshot, không dùng máy hosting đang vận hành. Đã thử luồng IIS tạo và hoàn tác trên Windows Server 2016 Standard, .NET 10.0.15, PowerShell 5.1; chưa xác nhận trên Windows Server 2019/2022/2025. Chuẩn bị IIS và công cụ quản lý, .NET 10 x64, PowerShell 5.1, MariaDB thử nghiệm và SQL Server thử nghiệm nếu cần. Có MSI agent lab chưa kiểm thử cài/gỡ; chưa có bộ cài MSI hoàn chỉnh cho panel. Đọc README về các chức năng đang tắt trước khi chạy.

## Chuẩn bị gói

Trên máy build có .NET 10 SDK, Node/npm và kết nối tải package, chạy `powershell -NoProfile -ExecutionPolicy Bypass -File installer/Build-Local.ps1 -Name vm-lab-01`. Đường dẫn gói `artifacts/vm-lab-01` phải chưa tồn tại. Copy gói bằng kênh tin cậy tới VM. Máy VM không cần Node để chạy bản build, nhưng cần .NET 10 ASP.NET Core Runtime x64. Không cấu hình kết nối tới database thật.

## Kiểm tra IIS và bù trừ

Lệnh sau **có tạo và xóa** một application pool, một website HTTP dừng và một thư mục rỗng trên VM; chỉ dùng khi đã xác nhận đây là VM bỏ đi. Nó sử dụng tên dựa trên GUID, host `.invalid` và cổng 49377; từ chối binding xung đột. Backup/snapshot trước khi chạy. Kiểm thử không khởi động site, không xác minh truy cập HTTP hay cách ly giữa hai tài khoản, và không khôi phục tự động khi tiến trình bị dừng đột ngột.

1. Chuẩn bị một thư mục gốc riêng trên ổ NTFS, cha và toàn bộ tổ tiên phải do administrator kiểm soát và không cho tenant sửa/đổi tên. Đường dẫn và mọi tổ tiên không được là reparse point. Thư mục gốc phải không kế thừa ACL, owner là administrator/SYSTEM/tài khoản chạy agent, và không cấp quyền cho danh tính không tin cậy. Cấp quyền đầy đủ cho SYSTEM và Administrators. Đây là điều kiện bắt buộc; kiểm tra ACL gốc không chứng minh toàn bộ tổ tiên an toàn.
2. Mở PowerShell 5.1 bằng administrator trên VM. Từ thư mục gói đặt `ESC_IIS_LAB_PRIVATE_ROOT` thành đường dẫn tuyệt đối tới thư mục gốc vừa chuẩn bị, đặt `ESC_IIS_LAB_CONFIRM` thành `DISPOSABLE_VM_ONLY`, rồi chạy `./agent/Agent.exe --iis-vm-smoke`.
3. Chỉ mã thoát 0 cùng `VerifiedAndRemoved` nghĩa là luồng tạo và bù trừ trong lần đó đã hoàn tất. `RolledBack` nghĩa là tạo chưa hoàn tất nhưng các bước đã xác nhận được bù trừ; `NeedsAttention`, mã thoát 2, lỗi, mất điện hoặc dừng tiến trình yêu cầu kiểm tra thủ công. Kết quả in `jobId`; tên pool/site/thư mục là `ESC_` cộng GUID không có dấu gạch. Không xóa đệ quy hay xóa tài nguyên khác để thử lại.
4. Sau kiểm thử, đối chiếu application pool, website, binding và thư mục; ghi lại kết quả, cấu hình OS, IIS và .NET. Cần kiểm thử thêm trường hợp lỗi từng bước, ACL dưới hai danh tính application pool thực, cập nhật/xóa/dừng website và phục hồi sau crash trước khi cho phép worker gọi các bước này.

## Kiểm thử MariaDB

`tests/Run-DisposableMariaDb.ps1` dành cho máy phát triển hoặc VM đã có MariaDB portable 11.8.10 tại `.tools/mariadb/mariadb-11.8.10-winx64`, .NET SDK và cổng localhost 23316, 18575, 18576 còn trống. Script tạo database và credentials tạm trong `.tools`, chỉ nghe loopback, chạy migration, kiểm thử API, mTLS và worker lab, sau đó dừng tiến trình và xóa thư mục data vừa tạo nếu vượt qua kiểm tra đường dẫn. mTLS test nhập khóa certificate test tạm vào key container của tài khoản Windows để Schannel hoạt động, không cài CA vào kho tin cậy. Trường hợp crash cưỡng bức có thể cần kiểm tra tài nguyên tạm. Chưa kiểm thử dưới Service Control Manager.

## Giới hạn hiện tại

API thử nghiệm chỉ chấp nhận kết nối localhost; auth/mTLS chưa sẵn sàng production, chưa có thu hồi certificate, rotation hoặc bảo vệ đăng nhập phân tán. Chưa có SQL Server provisioning hoạt động, sửa/xóa website, cơ chế khôi phục crash, MSI, hay chứng nhận tương thích OS. Worker mTLS test chỉ đánh dấu công việc cần kiểm tra và không thực thi IIS. Không dùng dữ liệu thật hoặc bí mật production.

## Kiểm thử SQL Server lab

Ngày 08/12/2026, trên VM Windows Server 2016 và SQL Server 2017 (14.0.1000.169), adapter trả `Created`/`verified`; login thử đã đăng nhập qua TLS có kiểm tra certificate, có `db_datareader` và `db_datawriter`, không có `db_owner` hoặc quyền tạo bảng. Đã thử insert/update/select/delete trên bảng do quản trị viên tạo, sau đó dọn thủ công đúng database/login của job và xác nhận cả hai không còn. Thử nghiệm này chưa xác nhận cách ly giữa nhiều tenant hay phục hồi lỗi từng bước.

VM được đổi instance `MSSQLSERVER2017` từ Windows-only sang mixed mode, cấu hình certificate tự ký dành riêng cho lab (thumbprint `22DC58456F815F25441C2C2E91CD08556B194210`, hết hạn 08/03/2027) trong LocalMachine/My; phần công khai được tin cậy tại CurrentUser/Root của Administrator. Chỉ tài khoản dịch vụ SQL được cấp thêm quyền đọc private key. Dịch vụ SQL và Launchpad đã khởi động lại và hoạt động. Đây là cấu hình thử nghiệm; tin cậy certificate hiện chỉ được kiểm tra dưới tài khoản Administrator, không đại diện cho Service LocalService hay production.

`Agent.exe --sql-vm-smoke` **tạo database, SQL login và database user thật**. Chỉ chạy trên SQL Server 2017+ riêng trong VM bỏ đi, sau khi xác minh kết nối TLS với certificate tin cậy và snapshot. Lệnh chỉ chấp nhận SQL instance `localhost`/`localhost\instance`/`127.0.0.1`, yêu cầu process chạy administrator và `ESC_SQL_LAB_CONFIRM=DISPOSABLE_VM_ONLY`; việc dùng localhost không chứng minh máy là VM. Cung cấp `ESC_SQL_LAB_CONNECTION` và `ESC_SQL_LAB_LOGIN_PASSWORD` bằng cơ chế an toàn của VM; chỉ dùng mật khẩu test, không ghi vào mã nguồn hay chia sẻ trong chat. SQL Server trace/audit có thể ghi lại lệnh DDL động chứa mật khẩu.

Kết quả trả job ID, database và login tạo theo GUID, cùng stage. Người dùng database chỉ được gán `db_datareader` và `db_datawriter`, không gán `db_owner`. Lệnh không tự xóa database/login: nếu bị lỗi sau khi bắt đầu DDL, kết quả là `NeedsAttention`, kể cả khi trạng thái thực chưa rõ; cần kiểm tra thủ công trên VM. Mã thoát 0 chỉ cho biết các kiểm tra mà adapter thực hiện đã qua, không thay thế kiểm thử đăng nhập, quyền, cô lập tenant và khôi phục. Thao tác này chưa nối với API/worker và chưa phải SQL Server provisioning hoàn chỉnh.

## MSI agent lab

Build trên máy phát triển bằng `installer/Build-AgentMsi.ps1` sau khi cài WiX 5.0.2. MSI chưa ký, chỉ chứa agent, không cài runtime, API hay MariaDB; yêu cầu .NET 10 runtime và Windows Server. Metadata có điều kiện `ESCLAB=1`, nhưng điều kiện đó không phát hiện được máy production: chỉ cài sau khi xác nhận VM bỏ đi. Ngày 08/12/2026, VM Windows Server 2016 từ chối cài thiếu xác nhận; cài có xác nhận, service khởi động thủ công dưới LocalService, dừng và gỡ thành công. Service cùng `Agent.exe` không còn sau gỡ. Chưa kiểm thử mTLS, mở certificate hay quyền ghi log dưới service.
