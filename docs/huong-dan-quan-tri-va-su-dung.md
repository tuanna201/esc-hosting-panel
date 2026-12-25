# ESC Hosting Panel v1 · Hướng dẫn quản trị và sử dụng

**Bản đối chiếu:** `afbb917` · **Ngày:** 11/12/2026 · **Môi trường:** Windows Server 2016 thử nghiệm.

Tài liệu dành cho quản trị viên vận hành máy chủ, đại lý và khách hàng sử dụng hosting. Các bước dưới đây giả định API và giao diện đã được triển khai, người đọc đã có địa chỉ panel và tài khoản. Việc nghiệm thu Agent, IIS, sao lưu và phục hồi trên Windows Server 2016 còn đang thực hiện. Hãy thực hành trên website thử nghiệm trước khi áp dụng cho dịch vụ khách hàng.

## 1. Bắt đầu theo vai trò

| Người dùng | Điểm bắt đầu | Kết quả cần thấy |
|---|---|---|
| Quản trị viên (Admin) | Máy chủ Windows → Quản lý Tenant → Gói hosting → Gói đăng ký | Tenant có thành viên, máy chủ được phân bổ và subscription đang hoạt động |
| Đại lý (Reseller) | Trang chủ → Thuê bao → mở thuê bao → Website & Miền | Thấy đúng tenant được cấp và tài nguyên cần quản lý |
| Khách hàng (Customer) | Trang chủ → Thuê bao → mở thuê bao → Website & Miền | Thấy website của mình và các tác vụ được cấp quyền |

**Tenant** là phạm vi sở hữu tài nguyên. **Gói hosting** quy định các giới hạn và tính năng. **Gói đăng ký** (subscription) gắn một tenant với một gói hosting. Khi có nhiều tenant hoặc website cùng tên gần giống nhau, đối chiếu cả tenant, tên miền và máy chủ trước khi thay đổi.

### Đăng nhập và bảo vệ tài khoản

1. Mở địa chỉ panel do quản trị viên cung cấp. Nhập **Tên đăng nhập**, **Mật khẩu** và mã xác thực nếu tài khoản đã bật MFA. Khi mất thiết bị xác thực, chọn **Dùng mã khôi phục** và nhập một mã còn hiệu lực.
2. Sau khi đăng nhập, xem vai trò và số tenant ở **Trang chủ**. Nếu thiếu tenant hoặc website, cung cấp tên tài khoản và tenant cho quản trị viên kiểm tra phân bổ.
3. Để bật MFA, vào **Tài khoản của tôi**, nhập mật khẩu, chọn **Đăng ký MFA**. Thêm khóa vào ứng dụng xác thực, nhập mã 6 chữ số và xác nhận. Lưu các mã khôi phục vào kho mật khẩu rồi đăng nhập lại.
4. Trong **Quản lý phiên**, thu hồi phiên không còn sử dụng. Chọn **Đăng xuất** khi hoàn thành công việc trên máy dùng chung.

## 2. Quản trị viên · Chuẩn bị dịch vụ cho một khách hàng

1. **Kiểm tra máy chủ.** Trong **Máy chủ Windows**, đối chiếu mã máy chủ, chứng chỉ công khai và trạng thái kích hoạt. Trên máy thử, chạy `Get-Service ESCPanelAgentLab` để kiểm tra dịch vụ Agent. Vào **Giám sát → Đọc máy chủ**, kiểm tra thời điểm nhận số liệu gần nhất, dung lượng trống và trạng thái tiếp nhận website mới. Dịch vụ Windows đang chạy mới chỉ xác nhận tiến trình đã khởi động.
2. **Cấp tài khoản và quyền.** Vào **Khách hàng & Đại lý** để tạo tài khoản đúng vai trò. Trong **Quản lý Tenant**, tạo hoặc chọn tenant rồi gán thành viên. Phân bổ máy chủ cho tenant trong **Máy chủ Windows**. Đổi vai trò sẽ thu hồi phiên và xóa phân quyền tenant cũ, vì vậy cần kiểm tra và gán lại quyền sau thay đổi.
3. **Tạo gói hosting.** Trong **Gói hosting**, đặt số website, tên miền, database, số bản sao lưu, hạn lưu, dung lượng, băng thông và tính năng PHP, ASP.NET hoặc SSL theo dịch vụ. Kiểm tra đơn vị trên biểu mẫu trước khi lưu.
4. **Tạo gói đăng ký.** Vào **Gói đăng ký**, chọn tenant và gói hosting, tạo subscription rồi kiểm tra trạng thái `active`. Khi website đầu tiên được phân bổ, subscription gắn với máy chủ đó. Những website tiếp theo của cùng subscription dùng chung máy chủ.
5. **Kiểm tra bàn giao.** Dùng tài khoản thử thuộc tenant để tải danh mục website. Bàn giao địa chỉ panel, tên tài khoản, tenant, tên subscription và đầu mối hỗ trợ. Gửi thông tin xác thực qua kênh riêng.

**Vận hành hằng ngày.** Trong **Giám sát**, đọc cảnh báo và lịch sử số liệu trước khi điều chỉnh năng lực. Khi bảo trì, bật **Bảo trì: ngừng tiếp nhận website mới**. Kiểm tra lại Agent và dung lượng trước khi mở tiếp nhận. Nếu vượt quota đĩa, xem mức sử dụng toàn subscription. FSRM áp dụng ở thư mục subscription trên bố cục lưu trữ được hỗ trợ. Lỗi `subscription_storage_migration_required` cần quản trị viên xử lý bố cục cũ trước khi cấp phát thêm.

## 3. Người dùng hosting · Đưa một website vào hoạt động

1. Vào **Thuê bao → mở thuê bao → Quản lý trong bảng điều khiển khách hàng** (hoặc tìm "Website" ở ô Tìm chức năng) → Tải danh mục website và máy chủ → Thêm Website**. Chọn tenant, subscription đang hoạt động, máy chủ phù hợp hoặc **Tự động chọn máy chủ**. Nhập tên website, hostname và cổng theo cấu hình thử nghiệm.
2. Chọn **Tạo website (xếp hàng)**. Theo dõi **Lịch sử tác vụ** và làm mới kết quả. Trạng thái đang chờ cho biết API đã nhận yêu cầu. Chỉ xác nhận website hoạt động sau khi tác vụ thành công và truy cập đúng hostname trả về nội dung dự kiến.
3. Để đổi thư mục gốc hoặc runtime, dùng **Stop**, chờ tác vụ dừng thành công, rồi mở **Hosting Settings**. Nhập Document Root tương đối trong vùng website, chọn runtime và **Lưu & xếp hàng áp dụng**. Khi tác vụ hoàn tất, dùng **Start** và mở lại website. PHP cần được đăng ký FastCGI trên máy chủ. Giá trị RAM là ngưỡng tái khởi động Application Pool.
4. Để thêm hostname, mở **Quản lý tên miền**, nhập tên đầy đủ và chọn loại. Sau khi đăng ký, kiểm tra riêng bản ghi DNS, binding IIS và phản hồi HTTP cho hostname mới. Mục **Chờ cấu hình IIS** cho biết vẫn còn bước cấu hình.
5. Để dùng HTTPS, mở **SSL tự động → Bật tự động** nếu gói cho phép. Quản trị viên kiểm tra worker ACME và khả năng truy cập HTTP-01. Sau khi cấp chứng chỉ, mở URL HTTPS và đối chiếu hostname, ngày hết hạn, nội dung trang.

### Nội dung, database và triển khai

| Nhu cầu | Thao tác | Kiểm tra sau khi làm |
|---|---|---|
| Sửa tệp nhỏ | Thuê bao → mở thuê bao → **Các tập tin** → chọn website → nhập đường dẫn tương đối và nội dung UTF-8 → **Xếp hàng thao tác**. Giới hạn giao diện là 1 MiB. | Xem lịch sử thao tác rồi đọc lại tệp. |
| Truyền nhiều tệp | **FTP / SFTP** → chọn website → tạo hồ sơ. Với SFTP, cung cấp khóa công khai. Với FTPS, dùng cổng được cấp và bật TLS trong phần mềm truyền tệp. | Chờ hồ sơ có hiệu lực rồi thử tải lên và đọc lại một tệp thử. |
| Tạo cơ sở dữ liệu | **Cơ sở dữ liệu → Tải website** → chọn website, engine đã đăng ký và quota → **Tạo database**. | Sau khi Agent tạo xong, chọn **Xem một lần** trong 15 phút và lưu mật khẩu. Kiểm tra kết nối từ ứng dụng. |
| Chuyển hướng hoặc trang lỗi | **Redirect & Error Pages** → chọn website, loại rule, đường dẫn nguồn và đích. Tệp trang lỗi phải nằm trong Document Root. | Mở URL nguồn để kiểm tra mã HTTP, đích chuyển hướng hoặc nội dung trang lỗi. |
| Tác vụ định kỳ | **Scheduled Tasks** → chọn HTTP GET hoặc PHP Script, nhập đường dẫn và lịch, bật trạng thái mong muốn rồi lưu. | Kiểm tra Agent đã đồng bộ và ứng dụng ghi nhận lần chạy thử. |
| Triển khai mã từ GitHub | **GitHub Deployment** → chọn website, repo HTTPS công khai trên github.com và nhánh → lưu → **Deploy ngay**. Có thể chỉ định commit SHA. | So khớp commit gần nhất và thử trang chính. Agent dừng IIS trong lúc sao chép. Chuẩn bị sẵn nội dung đã build nếu ứng dụng cần bước build. |

## 4. Sao lưu và phục hồi

1. Trong **Sao lưu & Phục hồi**, chọn **Tải website**, chọn đúng website rồi **Tải backup**. Chọn phạm vi, số ngày lưu và **Sao lưu ngay**. Chọn **Full — Files + Databases** khi cần phục hồi cả nội dung và cơ sở dữ liệu.
2. Khi tác vụ hoàn tất, mở **Chi tiết**. Kiểm tra thời điểm, phạm vi, hạn lưu và trạng thái xác minh của từng thành phần. Nếu cần tải bản sao, chọn **Export**, theo dõi đến khi bản xuất sẵn sàng rồi **Tải xuống** trước thời hạn hiển thị.
3. Để đặt lịch, chọn **Tải lịch**, chu kỳ, giờ UTC và thời hạn lưu. Bật sao lưu định kỳ, lưu lịch rồi kiểm tra lần chạy kế tiếp. Ví dụ, **02:00 UTC là 09:00 giờ Việt Nam**.
4. Khi phục hồi, chọn bản còn hạn có đầy đủ thành phần đã xác minh. Đối chiếu website đích và thời điểm dữ liệu sẽ quay về. Thống nhất khoảng gián đoạn vì bước chuyển dữ liệu sẽ dừng website. Đánh dấu xác nhận rồi chọn **Khôi phục**.
5. Sau phục hồi, kiểm tra tác vụ, truy cập HTTP/HTTPS, mở một tệp mẫu và đọc một bản ghi database đã biết. Với website thử nghiệm, thực hiện thêm một thao tác ghi qua ứng dụng. Ghi lại backup ID, giờ kiểm tra và kết quả.

**Gỡ website và giữ dữ liệu** là quy trình riêng. Trước khi dùng **Gỡ khỏi IIS**, xem trạng thái sao lưu và chính sách giữ dữ liệu. Trong **Lưu giữ / Khôi phục**, thao tác **Kiểm tra an toàn (chỉ đọc)** hỗ trợ rà soát. Đối với yêu cầu xóa vĩnh viễn, cần hết hạn lưu và hai quản trị viên khác nhau. Theo dõi trạng thái thực thi riêng sau bước phê duyệt.

## 5. Quản trị viên · Chuyển hosting giữa các máy ESC

Trong **Migration Hosting**, chọn tenant, website nguồn và bản backup đã xác minh. Chọn subscription, máy chủ và hostname thử nghiệm ở đích. Kiểm tra khả năng cấp phát website và database trên máy đích trước khi chọn **Bắt đầu migration**.

Dùng **Làm mới** để theo dõi trạng thái và **Advance coordinator** khi cần cho quy trình sang bước kế tiếp. Khi website đích đã được phục hồi, kiểm tra tệp, kết nối database và phản hồi ứng dụng bằng hostname thử nghiệm. Ghi kết quả ở **Xác nhận đã kiểm tra ứng dụng**. Chuyển DNS là một thao tác vận hành riêng. Nếu kiểm tra thất bại, chọn **Rollback: dừng đích**, kiểm tra lại website nguồn còn phục vụ và lưu mã tác vụ để điều tra. Quy trình giữa hai máy cần được nghiệm thu khi có máy đích thử nghiệm.

## 6. Xử lý sự cố và bàn giao ca

| Hiện tượng | Kiểm tra đầu tiên | Xử lý tiếp |
|---|---|---|
| Đăng nhập được nhưng danh mục trống | Vai trò, thành viên tenant, máy chủ phân bổ, trạng thái subscription | Admin chỉnh đúng liên kết rồi người dùng tải lại danh mục. |
| Tác vụ chờ lâu | Mã máy chủ nhận việc, trạng thái Agent, chứng chỉ, thời điểm heartbeat | Đối chiếu lịch sử trước khi gửi lại yêu cầu để tránh lặp thao tác IIS. |
| Lease hết hạn | **Khôi phục tác vụ** và trạng thái thực tế của IIS hoặc dữ liệu đích | Chuyển tác vụ sang diện cần kiểm tra. Ghi nhận thao tác đã thực hiện đến đâu trước khi quyết định chạy lại. |
| SSL vẫn chờ hoặc báo lỗi | Trạng thái worker, hostname, DNS và đường dẫn HTTP-01 | Đọc lỗi gần nhất, khắc phục rồi kiểm tra lại bằng trình duyệt. |
| Không chọn được bản phục hồi | Hạn lưu, phạm vi, trạng thái xác minh từng thành phần | Chọn bản đủ điều kiện. Nếu thiếu bằng chứng, giữ bản hiện có để kiểm tra. |
| Cần truy tìm một thay đổi | **Nhật ký hoạt động**, lọc theo tên thao tác hoặc kết quả | Ghi giờ, tài khoản, đối tượng, kết quả và Correlation ID. |

Khi gửi yêu cầu hỗ trợ, cung cấp **tenant, website, server ID, mã tác vụ hoặc Correlation ID, thời điểm kèm múi giờ, thao tác vừa thực hiện và thông báo lỗi nguyên văn**. Che mật khẩu, mã khôi phục, token, khóa API và khóa riêng trước khi gửi ảnh hoặc log.

### Tài liệu kỹ thuật đi kèm mã nguồn

- `docs/windows-agent-service.md` — cài và xác minh dịch vụ Windows Agent.
- `docs/service-plans-member-integration.md` — gói hosting, quota và tích hợp hệ thống thành viên.
- `docs/backup-restore-lab.md` — điều kiện và bài thử sao lưu, phục hồi.
- `docs/v0.3-fsrm-migration-github.md` — quota đĩa, chuyển hosting nội bộ và triển khai GitHub.
- `docs/development-progress.md` — tình trạng kiểm thử và các bước nghiệm thu còn lại.
