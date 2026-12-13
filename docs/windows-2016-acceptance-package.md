# Gói nghiệm thu Windows Server 2016 x64

Trên máy build có Git, Python 3.11+, .NET 10 SDK, Node 22 và npm, từ repo chạy:

    python installer/build_candidate.py artifacts/ESC-Panel-2016-RC.zip

Chọn đường dẫn mới trên ổ đĩa hỗ trợ hard link (NTFS trên Windows). Script build đúng HEAD đã commit, chạy Core.Tests, publish API và Agent kèm runtime, đóng gói Web và hai thư mục migration. Ghi lại SHA-256 của ZIP từ máy build. Trên máy nhận, so với kết quả Get-FileHash trước khi giải nén. Manifest ghi commit và hash từng tệp. Bản này dành cho nghiệm thu nội bộ.

Giải nén vào thư mục phiên bản riêng có quyền ghi giới hạn cho quản trị viên. Chạy API từ thư mục Api để đọc wwwroot và db đúng vị trí. Tham khảo docs/windows-agent-service.md cho tài khoản, chứng chỉ và đăng ký Agent. Bộ cài Install-AgentLab.ps1 dành cho VM thử nghiệm. Cấu hình kết nối MariaDB của panel, khóa JWT, chứng chỉ Agent và kết nối SQL Server của website ở máy đích theo tài liệu dự án. Giữ bí mật và dữ liệu website bên ngoài thư mục phiên bản.

Trước cập nhật, lưu cấu hình và bản sao database quản trị, xác minh có thể khôi phục, giữ thư mục bản cũ. Khi cần quay lại, ngừng nhận việc mới, đối chiếu các tác vụ đang chạy, dừng dịch vụ có liên quan và phục hồi phiên bản ứng dụng cùng schema tương thích. Bảo toàn dữ liệu mới phát sinh trong khoảng cập nhật.

## Kịch bản nghiệm thu

| Bước | Thao tác trên website thử | Bằng chứng cần lưu |
|---|---|---|
| 2 | Cấp website cho tenant A. Tạo database SQL Server, kết nối từ ứng dụng, ghi một bản ghi có mã riêng và đọc lại qua HTTP. Stop/Start IIS và kiểm tra lại sau khi khởi động lại VM thử. | Commit, server/site ID, job ID, URL, mã bản ghi, kết quả trước và sau khởi động lại |
| 3 | Ghi SHA-256 tệp mẫu và giá trị bản ghi SQL. Tạo full backup, phục hồi vào đích thử riêng, đọc lại tệp và bản ghi, thử ghi qua ứng dụng. Trên bản sao VM thử gián đoạn tác vụ và đối chiếu trạng thái trước khi retry. | Backup ID, checksum trước/sau, kết quả SQL và HTTP, trạng thái nguồn và đích |
| 4 | Đăng nhập bằng hai tài khoản thử thuộc hai tenant; kiểm tra danh mục và quyền đọc đối tượng qua API. Kiểm tra thu hồi chứng chỉ Agent thử và đối chiếu job hết lease với IIS thực tế. | Quyết định từ chối truy cập chéo tenant, kết quả chứng chỉ sau thu hồi, lịch sử xử lý job không bị lặp |

Chỉ dùng dữ liệu nội bộ. Lịch cắt dịch vụ và thử thu hồi chứng chỉ áp dụng cho Agent và VM chuyên dùng để nghiệm thu.

## MSI 1.0.0-rc.1 và kiểm tra dịch vụ trên Windows Server 2016

Dùng bản MSI trong artifact của job Windows đã đạt. Trên VM cô lập đã có snapshot,
từ PowerShell quản trị tại thư mục chứa MSI, chạy:

    msiexec.exe /i ESC-Panel-2016-RC.msi ESCLAB=1 /l*v installation.log

MSI cài API kèm Web, migration và Agent vào thư mục HostingPanelLab trong
Program Files của ESC. Hai dịch vụ ESCPanelApiLab và ESCPanelAgentLab dùng
LocalService và khởi động thủ công để quản trị viên có thể cấu hình trước.
MSI từ chối cài đè dịch vụ cùng tên. Chỉ dùng một cách cài Agent trên VM.

Sau khi hoàn tất cấu hình tài khoản dịch vụ, quyền đọc chứng chỉ, kết nối MariaDB
và mTLS theo docs/windows-agent-service.md và docs/multi-server-development.md,
kiểm tra API, heartbeat và quyền IIS trên VM. Trước bài thử reboot, cấu hình
hai dịch vụ panel khởi động tự động và xác nhận chúng đang chạy. Dùng script
trong ZIP với cổng API nội bộ (18575 khi bật mTLS). Với SQL instance có tên,
thêm cùng tham số -SqlService 'MSSQL$SQLEXPRESS' vào cả hai lệnh nếu phù hợp.

    .\Test-Panel2016.ps1 -Report .\before.json

Sau khi quản trị viên khởi động lại VM theo lịch, chờ dịch vụ sẵn sàng và chạy:

    .\Test-Panel2016.ps1 -BeforeReboot .\before.json -Report .\after.json

Đối chiếu thời điểm boot, trạng thái và chế độ khởi động trong hai báo cáo.
Mỗi lần chạy cần tên tệp kết quả mới. Kiểm tra thêm heartbeat sau reboot, thực hiện
tác vụ qua Agent và các bài thử ứng dụng, SQL, mTLS, phục hồi ở bảng trên.
Báo cáo trạng thái dịch vụ chỉ bao phủ một phần của quy trình nghiệm thu.

## Ký MSI tại máy build ESC

Sau khi duyệt mã SHA-256 của MSI đầu vào, dùng installer/Sign-PanelMsi.ps1 trên
máy ký của ESC. Truyền -Path, -ExpectedSha256, -Thumbprint của chứng thư Code
Signing ESC tại LocalMachine/My, -TimestampUrl của dịch vụ RFC 3161 và
-SignToolPath trỏ đến signtool.exe của Windows SDK. Script kiểm tra bản sao
trước khi ký, kiểm tra chữ ký và dấu thời gian rồi xuất tệp .signed.msi cùng
SHA-256 mới. Kiểm tra lại chính tệp đã ký trước khi phân phối. Mục đích của
bản RC vẫn là nghiệm thu nội bộ, kể cả sau khi ký.
