# Người dùng cơ sở dữ liệu (Plesk "Database users")

Trạng thái: mặc định **TẮT**. Chưa kiểm thử trên máy chủ Windows thật; phần Agent cho MySQL/MariaDB đã được thử với MariaDB thật trên Linux, phần SQL Server chỉ biên dịch (cần QA trên VM Windows dùng một lần).

## Cách bật
- Panel (API): `ESC_PANEL_DATABASE_USERS=1`. Cần sẵn khóa `ESC_PANEL_DATABASE_CREDENTIAL_KEY` như khi tạo cơ sở dữ liệu. Khi tắt, mọi API `database-users` trả 501 và Agent nhận 404 (không làm gì).
- Agent: `ESC_AGENT_DATABASE_USERS=1`, cùng các cổng đã có của cơ sở dữ liệu (`ESC_MYSQL_LAB_CONFIRM` / `ESC_SQL_LAB_CONFIRM`, chuỗi kết nối cục bộ). Khi Agent chưa bật cờ này, các tác vụ đứng chờ trong hàng đợi.
- Cả hai cờ phải bật trên **Panel trước, Agent sau**; tắt thì bỏ cờ (không cần rollback dữ liệu).

## Giao diện
*Tên miền → Cơ sở dữ liệu → tab **Quản lý người dùng*** (cần chọn tên miền trước). Danh sách người dùng, thêm người dùng, đổi quyền truy cập theo từng cơ sở dữ liệu (**Toàn quyền** hoặc **Chỉ đọc**), đổi mật khẩu, xóa. Danh sách tự làm mới trong lúc Agent còn đang xử lý.

## Quy tắc
- Người dùng thuộc **một website** và **một engine**; chỉ được cấp quyền trên các cơ sở dữ liệu *đã sẵn sàng* của đúng website và đúng engine đó. Tối đa 50 người dùng/website, 20 cơ sở dữ liệu/người dùng.
- *Tên người dùng* (3–32 ký tự, bắt đầu bằng chữ cái, chữ/số/`-`/`_`, không dùng tên hệ thống như `root`, `sa`) chỉ là nhãn hiển thị, không trùng trong cùng website. Tên đăng nhập thật trên engine do hệ thống tạo: `escx_` + mã người dùng (37 ký tự) nên không thể trùng với khách hàng khác. Agent chỉ chấp nhận đúng tên suy ra từ mã; tên khác bị từ chối trước khi chạm vào engine.
- **Mật khẩu do Agent tự sinh (48 ký tự) và chỉ hiển thị một lần trong 15 phút** — giữ chính sách của dự án: panel không nhận, không lưu rõ và không ghi log mật khẩu do người dùng nhập. Mật khẩu được mã hóa AES-GCM bằng khóa cơ sở dữ liệu. Tạo mới hoặc đổi mật khẩu chỉ được ghi nhận thành công khi mật khẩu đã được lưu để hiển thị.
- Tenant isolation: mọi API kiểm tra phiên, vai trò, thành viên tenant và website trong cùng transaction (cùng hàm kiểm tra với trang cơ sở dữ liệu). Khách hàng tenant khác nhận 403.
- Nhật ký kiểm toán (không có mật khẩu): `database.user.create.requested`, `…grants.requested`, `…password.requested`, `…remove.requested`, `…credential.reveal`, và kết quả của Agent `database.user.<create|sync|password|drop>.<completed|failed>`.

## Dữ liệu (migration 067)
`website_database_users`, `website_database_user_grants`, `database_user_operations` (mỗi người dùng chỉ một tác vụ đang chạy), `database_user_secrets`. Tài khoản đăng nhập tạo cùng cơ sở dữ liệu (`website_databases.login_name`) **không bị đụng tới** và vẫn hoạt động như cũ.

## Agent
Mỗi tác vụ lặp lại được an toàn (hết hạn lease thì được nhận lại):
- **MySQL/MariaDB**: `CREATE USER IF NOT EXISTS` rồi `ALTER USER` (mật khẩu luôn là mật khẩu vừa sinh), thu hồi quyền ở mọi schema `escd_…` đang có rồi `GRANT` đúng danh sách (Toàn quyền = `ALL PRIVILEGES`, Chỉ đọc = `SELECT, SHOW VIEW`), kiểm tra lại từ `information_schema`; xóa = `DROP USER IF EXISTS`.
- **SQL Server**: login + user theo từng cơ sở dữ liệu; Toàn quyền = `db_datareader`, `db_datawriter`, `db_ddladmin`; Chỉ đọc = `db_datareader`; cơ sở dữ liệu bị bỏ quyền thì user bị xóa khỏi cơ sở dữ liệu đó. **Chưa chạy thử trên SQL Server thật.**

## Giới hạn đã biết / việc nên làm tiếp
- Xóa/hủy thuê bao (purge) hiện **chưa** xóa các người dùng `escx_…` trên engine (chỉ xóa cơ sở dữ liệu và tài khoản `escu_…` cũ). Cần thêm bước xóa người dùng vào luồng purge trước khi bật cờ trên production.
- Người dùng tạo ở đây truy cập từ `localhost` (cùng máy chủ), giống tài khoản hiện có; chưa có "cho phép truy cập từ xa".
- Chưa có hạn mức số người dùng theo gói dịch vụ/đại lý (chỉ giới hạn cứng 50/website).
- Tài khoản đăng nhập mặc định của từng cơ sở dữ liệu (`escu_…`) chưa hiện trong tab này.
