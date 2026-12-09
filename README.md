# ESC Hosting Panel — Windows Edition 0.1.0 Alpha

Project độc lập đang phát triển. **Chưa phải bản hosting panel hoàn chỉnh và không dùng production.** Có luồng API đến agent tạo website trong cấu hình lab đặc biệt, đã thử trên VM; mặc định các thao tác IIS có ghi bị tắt.

## Tình trạng

| Thành phần | Tình trạng |
|---|---|
| API, Vue 3 | Build được; giao diện Việt/Anh, kiểm tra dữ liệu, dashboard máy chạy API, dashboard agent lab chỉ dành cho quản trị viên và giao diện công việc. API mặc định chỉ chấp nhận loopback. |
| Tài khoản và RBAC | Có đăng nhập/JWT và quyền tenant **thử nghiệm, mặc định tắt**. Có kiểm thử tài khoản vô hiệu hóa, tenant khác và giới hạn đăng nhập theo tiến trình. Chưa có bootstrap an toàn, MFA, lockout bền vững, quản lý/thu hồi phiên riêng lẻ hay bảo vệ production. |
| MariaDB và audit | Có migration runner thử nghiệm kiểm tra thứ tự, checksum và bước bị gián đoạn; có audit và hàng đợi. Đã thử trên MariaDB portable localhost. Chưa có nâng cấp production, chính sách phân quyền DB triển khai hay bảo vệ audit bất biến hoàn chỉnh. |
| Hàng đợi | Kiểm tra tenant và máy chủ được gán, idempotency, audit giao dịch và lease độc quyền. Agent lab chỉ nhận schema công việc phiên bản 1; lease hết hạn không tự thực thi lại. Nhánh worker thực thi IIS chỉ bật trong lab; khôi phục sự cố tự động chưa hoàn chỉnh. |
| Agent / mTLS | Có kiểm kê IIS chỉ đọc và kênh mTLS **test-only** ràng buộc localhost và database test; đã thử handshake, gửi CPU/RAM/ổ đĩa/trạng thái W3SVC/WAS và worker dưới console host. Worker mặc định chỉ đánh dấu việc cần kiểm tra; nhánh tạo IIS lab đã thử bằng console. MSI service LocalService đã thử cài, chạy và gỡ; chưa thử mTLS dưới service, thu hồi/luân chuyển certificate hoặc kết nối từ xa. |
| IIS / NTFS | Trên VM Windows Server 2016, luồng lab API-agent đã tạo pool, thư mục ACL và site; kiểm tra HTTP 200 và dọn tài nguyên thành công. Có journal và giữ tài nguyên khi trạng thái không chắc chắn. Đã có luồng deprovision IIS xếp hàng: xác minh đúng site/pool/binding/ACL, dừng rồi gỡ site + application pool, đánh dấu `deprovisioned_utc` sau khi agent xác minh; file website, database, backup và certificate được giữ nguyên. Chưa kiểm thử deprovision trên IIS thật, chưa có purge/retention dữ liệu, chưa kiểm thử cách ly giữa tenant thực hoặc phục hồi tự động sau crash. |
| SQL Server | Adapter lab chưa nối worker/API. Trên SQL Server 2017 của VM Windows Server 2016 đã tạo database/login, xác thực TLS, kiểm tra đăng nhập, vai trò và đọc/ghi rồi dọn thủ công tài nguyên thử. Chưa có quản lý secret hoặc rollback tự động; provisioning qua panel chưa hoạt động. |
| Installer | Trên VM Windows Server 2016 đã kiểm thử chốt lab, cài MSI, khởi động/dừng service LocalService và gỡ; không bao gồm cài API/MariaDB, không có kiểm tra runtime đầy đủ hay chữ ký số. |
| Linux / member.esc.vn | Mới chuẩn bị hợp đồng hàng đợi có platform, server và phiên bản; chưa có Linux agent hay tích hợp billing. |

## Tương thích và môi trường

Mục tiêu là .NET 10 x64 trên Windows Server 2016–2025, PowerShell 5.1, IIS và MariaDB. [Bảng hỗ trợ .NET của Microsoft](https://learn.microsoft.com/en-us/dotnet/core/install/windows) liệt kê các phiên bản Windows Server đó; đây **không phải kết quả kiểm thử ứng dụng trên từng hệ điều hành**. Bảng [tương thích SqlClient](https://learn.microsoft.com/en-us/sql/connect/ado-net/sqlclient-driver-support-lifecycle) hiện liệt kê SQL Server 2017 trở lên; Windows Server 2016 là yêu cầu hệ điều hành riêng, không chứng minh hỗ trợ SQL Server 2016.

Hướng dẫn VM, điều kiện ACL, snapshot và cách kiểm tra kết quả nằm tại [docs/vm-test.md](docs/vm-test.md). Không đưa dữ liệu hoặc mật khẩu production vào môi trường thử nghiệm.

## Chạy API và giao diện cục bộ

Cần .NET 10 SDK và Node/npm trên máy phát triển. Trên PowerShell 5.1, chạy `powershell -NoProfile -ExecutionPolicy Bypass -File installer/Check-Prerequisites.ps1`. Trước lần chạy .NET đầu tiên trên VM, đặt `$env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false'` để tránh tự tạo certificate phát triển. Trong terminal API đặt `ESC_PANEL_DEV_KEY` thành khóa ngẫu nhiên tối thiểu 32 ký tự rồi chạy từ `src/Api`:

```powershell
dotnet run --urls http://127.0.0.1:5000
```

Từ `src/Web`, chạy `npm ci` rồi `npm run dev` và mở URL localhost được in ra. Metrics và validation cần khóa thử nghiệm; health endpoint công khai trên loopback. Không đưa khóa vào Git. Không đặt API sau reverse proxy: proxy cục bộ có thể che địa chỉ nguồn.

Để tạo gói thử nghiệm, chạy `powershell -NoProfile -ExecutionPolicy Bypass -File installer/Build-Local.ps1 -Name vm-lab-01`. Tên thư mục kết quả phải chưa tồn tại. Gói gồm API, giao diện và agent; máy chạy gói cần .NET 10 ASP.NET Core Runtime x64 nhưng không cần Node. Đặt khóa thử nghiệm, chạy `dotnet Api.dll --urls http://127.0.0.1:5000` từ thư mục gói. Gói không cài service hoặc thay đổi IIS.

## API thử nghiệm

- `GET /api/v1/health` là kiểm tra sức khỏe không xác thực trên loopback.
- `POST /api/v1/validate/site`, `GET /api/v1/metrics/host` và `GET /api/v1/metrics/services` yêu cầu header `X-ESC-Dev-Key`. Metrics này là CPU/RAM/ổ đĩa và trạng thái W3SVC/WAS của máy chạy API. Dashboard agent lab dùng endpoint và quyền admin riêng; chưa có kết nối từ xa.
- `GET /api/v1/tenants/{tenantId}/jobs/{jobId}` đọc trạng thái một job cụ thể (kèm `leaseExpired`) và vẫn kiểm tra JWT cùng quyền `SiteRead` của tenant; trả `404` nếu job không thuộc tenant hoặc không tồn tại.
- Đăng nhập/JWT mặc định tắt. Chỉ trong VM cô lập, chuẩn bị database test, tài khoản và gán server/tenant, đặt `ESC_PANEL_EXPERIMENTAL_AUTH=1`, `ESC_PANEL_DATABASE` và `ESC_PANEL_JWT_KEY` (base64 của ít nhất 32 byte ngẫu nhiên). `POST /api/v1/auth/login` trả JWT 10 phút; `GET /api/v1/auth/me` và `GET /api/v1/tenants/{tenantId}/jobs` dùng Bearer token. Vai trò và tenant được đọc lại từ DB mỗi lần gọi. Giới hạn 5 lần đăng nhập/phút theo tiến trình không thay thế bảo vệ brute-force phân tán.
- `POST /api/v1/tenants/{tenantId}/jobs` cần Bearer token, header `Idempotency-Key` và JSON như `{"serverId":"server-a","platform":"windows","name":"demo","hostname":"demo.example.com","port":80}`. API kiểm tra tenant và server được gán, ghi job và audit cùng giao dịch. HTTP 202 nghĩa là **đã xếp hàng**, không phải đã tạo website.

Giao diện chỉ giữ JWT trong bộ nhớ trang; làm mới trang mất phiên. Chưa có màn hình bootstrap tài khoản, server hay certificate.

## Agent, IIS và mTLS lab

`dotnet src/Agent/bin/Debug/net10.0-windows/Agent.dll --inventory` xuất JSON tài nguyên máy, W3SVC/WAS và IIS site/binding chỉ đọc. Mã thoát 2 nghĩa là IIS không khả dụng hoặc thiếu quyền. Kết quả có thể chứa tên miền nội bộ. Đã chạy thành công trên VM Windows Server 2016.

Kênh mTLS chỉ bật với cấu hình lab rõ ràng, database cố định `127.0.0.1:23316/esc_panel_test` và listener `127.0.0.1:18576`. Đã kiểm thử certificate đăng ký/chưa đăng ký, account server vô hiệu hóa, lease và worker lab console; không chấp nhận báo thành công IIS giả. `--lab-check` và worker lab mặc định chỉ đánh dấu việc cần kiểm tra, không thực hiện IIS. Một nhánh thử nghiệm riêng có thể tạo website tạm trên VM khi bật đồng thời các cờ an toàn dành riêng cho lab; nhánh này đã được thử đầu cuối trên VM Windows Server 2016 với MariaDB 10.11.19, chỉ dùng listener loopback, host `.invalid` và cổng 49377, không dùng production. Nhật ký từng bước lưu dưới thư mục lab có ACL bảo vệ; nếu mất kết nối hoặc kết quả không chắc chắn thì cần kiểm tra thủ công và không tự chạy lại job. Certificate pin và CA đã kiểm tra nhưng **không kiểm tra thu hồi chứng chỉ**; chưa dùng production. Windows Schannel nhập private key test tạm vào key container tài khoản chạy và giải phóng khi tiến trình kết thúc bình thường; test không cài CA vào kho tin cậy.

Các bước IIS nội bộ và lệnh `--iis-vm-smoke` được chặn mặc định; cách chuẩn bị VM và hiểu kết quả ở tài liệu VM. Khi kết quả commit không chắc chắn, ACL thay đổi, thư mục không rỗng hoặc bù trừ lỗi, phải kiểm tra thủ công. Không tự xóa đệ quy dữ liệu website.

## Website Retention / Restore / Purge (lab)

Khi Agent xác minh gỡ website khỏi IIS, dữ liệu được giữ lại mặc định **30 ngày**. Hệ thống có API và giao diện để xem thời hạn, yêu cầu khôi phục, yêu cầu purge, duyệt purge bằng quản trị viên thứ hai (chỉ sau khi hết thời gian lưu giữ) và hủy yêu cầu. Mọi thay đổi trạng thái đều ghi audit.

**Quan trọng:** Restore/Re-activate hiện mới ghi yêu cầu để kiểm tra thủ công; **chưa tự tạo lại IIS/site**. Purge hiện chỉ là quy trình phê duyệt hai người; **chưa có worker xóa file, database, certificate hoặc backup**. Không xóa tự động khi hết hạn retention. Chi tiết và các trường hợp QA: [docs/website-retention-purge.md](docs/website-retention-purge.md).

Đã bổ sung bước **Windows Agent staging**: kiểm tra thư mục retained và SHA-256 từng file, dựng lại IIS ở trạng thái stopped sau khi đối chiếu checksum snapshot tin cậy, quarantine file có thể rollback, cùng ledger 4 tài nguyên cho Purge. **Chưa kết nối API/Agent lease với các bước này; chưa tự chạy Restore/Purge; chưa có xóa vật lý.** Checksum snapshot mới không đồng nhất với backup-set manifest hiện tại: phải xác minh artifact backup độc lập trước khi kích hoạt executor. Xem [docs/retention-executor-lab.md](docs/retention-executor-lab.md).

## Kiểm thử

Cài thư viện giao diện bằng `npm ci`, rồi chạy `powershell -NoProfile -ExecutionPolicy Bypass -File tests/Run-All.ps1`. Bộ này chạy kiểm thử lõi, API localhost, agent, ACL mới trong workspace, cú pháp PowerShell và build frontend; mặc định bỏ qua DB. Kiểm thử ACL tạo các thư mục mới trong `.tools/acl-tests`, không chứng minh hai tenant thực không truy cập lẫn nhau.

`tests/Run-DisposableMariaDb.ps1` chuẩn bị DB và credentials tạm trên localhost, chạy migration và kiểm thử tích hợp (gồm JWT, tenant, audit, hàng đợi, mTLS và worker lab), rồi dừng tiến trình và dọn thư mục DB vừa tạo sau kiểm tra đường dẫn. Điều kiện cài MariaDB portable, cổng và tác động của certificate được nêu trong tài liệu VM. Các trường hợp kiểm thử lỗi migration/rollback chỉ dành cho database bỏ đi. Nếu bị ngắt cưỡng bức, kiểm tra và dọn riêng tài nguyên test sau khi xác minh đường dẫn.

Một số lần restore trong môi trường bị hạn chế mạng có cảnh báo không truy cập được dữ liệu advisory; chạy lại kiểm tra phụ thuộc khi có mạng. Tại thời điểm thử nghiệm đã kiểm tra NuGet API/Agent và npm không báo lỗ hổng theo nguồn truy vấn lúc đó; điều này không thay thế rà soát bảo mật.

Trong lab, agent có thể gửi snapshot CPU/RAM/ổ đĩa và W3SVC/WAS qua mTLS tới MariaDB; `GET /api/v1/tenants/{tenantId}/servers/{serverId}/metrics` chỉ cho Admin và yêu cầu server được gán tenant. Snapshot có thời điểm API nhận, không phải dữ liệu lịch sử; chưa kiểm thử agent trên máy khác hoặc Windows Service.

Workflow `.github/workflows/windows-tests.yml` chuẩn bị kiểm thử cục bộ trên GitHub-hosted Windows 2022 và 2025 khi repository được đưa lên GitHub. Workflow chưa chạy trong phiên này, không kiểm tra IIS ghi, MariaDB/mTLS tích hợp hay Windows Server 2016/2019; không suy ra tương thích từ cấu hình workflow.

Các bước dừng/khởi động site đã được kiểm thử trong luồng lab trên IIS thật. Thay binding HTTP trên site dừng đã được viết và build nhưng chưa kiểm thử IIS thật. Luồng `removeIis` hiện chỉ deprovision IIS và ghi tombstone sau khi xác minh; nó cố ý không xóa thư mục website, database, backup hoặc certificate. Cleanup dữ liệu phải là workflow retention riêng, có xác nhận rõ ràng và không được suy diễn từ việc gỡ IIS. Thay binding chỉ chấp nhận cấu hình dự kiến; lỗi commit không rõ kết quả cần kiểm tra thủ công.

`installer/Build-AgentMsi.ps1` build MSI riêng cho agent lab bằng WiX 5.0.2 đã cài trong workspace. MSI yêu cầu xác nhận `ESCLAB=1` và Windows Server khi cài mới; điều kiện này không chứng minh máy là VM. Trên VM Windows Server 2016, cài không có `ESCLAB=1` đã bị từ chối; cài có xác nhận, chạy/dừng service bằng LocalService và gỡ đều thành công. Chưa kiểm thử mTLS hoặc khóa certificate dưới service. MSI chưa ký số và không phải installer sản phẩm hoàn chỉnh.



Trên VM Windows Server 2016, MariaDB portable 11.8.10 không khởi động do thiếu DLL ICU của hệ điều hành; 10.11.19 đã chạy và vượt qua các bài kiểm tra DB/mTLS trong VM. Luồng API, agent mTLS, tạo IIS, kiểm tra HTTP 200 và dọn tài nguyên đã chạy thành công trên VM Server 2016. Các lỗi 503, 401 và một lần commit IIS không rõ trạng thái đã được xử lý trong mã thử nghiệm; đã kiểm tra giữ lại phụ thuộc khi chưa rõ trạng thái. Chỉ kiểm thử trên loopback với worker console và hostname .invalid; kết nối liên máy, service thực và xử lý lỗi sau khi mất điện vẫn cần kiểm thử. Site, pool và thư mục thử được dọn; nhật ký được giữ lại.


