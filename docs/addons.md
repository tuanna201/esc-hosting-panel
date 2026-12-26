# Dịch vụ bổ sung (add-on services)

Tính năng tương đương "Các dịch vụ bổ sung" của Plesk: mở rộng hạn mức hoặc quyền của một thuê bao **mà không đổi gói**.

## Bật / tắt
- Mặc định **TẮT**. Bật bằng biến môi trường `ESC_PANEL_ADDONS=1` trên dịch vụ API rồi khởi động lại API.
- Khi tắt: các API ghi trả 501; `GET /api/v1/admin/addons` trả `{enabled:false}`; hạn mức hiệu lực = đúng hạn mức của gói (hành vi cũ, không đổi).
- Bảng `service_addons` và `subscription_addons` luôn được tạo (migration 065) nhưng không được đọc khi cờ tắt.

## Quy tắc tính hạn mức hiệu lực
`hiệu lực = hạn mức gói + Σ (extra của dịch vụ × số lượng)`, chỉ tính dịch vụ **đang cấp** (`enabled=1`).
- Giới hạn trần theo kiểu cột (65535 cho giới hạn theo website, 2147483647 cho MB) bằng `LEAST`, nên không tràn số.
- Quyền PHP / ASP.NET / SSL: hạn mức gói **HOẶC** có dịch vụ cấp quyền. Dịch vụ bổ sung không bao giờ rút bớt quyền.
- CPU, RAM, số ngày giữ bản sao lưu không đổi theo dịch vụ bổ sung.
- Chỉ sửa một chỗ: `MariaDbHostingQuota.LockSubscriptionAsync`, nên mọi thao tác kiểm tra hạn mức (tạo website, tên miền, CSDL, sao lưu, tác vụ, FTP, dung lượng) đều dùng cùng số liệu.

## Quản trị (chỉ Admin)
- `GET/POST /api/v1/admin/addons`, `PUT /api/v1/admin/addons/{id}` — danh mục. Không có xóa: dịch vụ ngừng cấp thì ngừng được tính cho mọi thuê bao và không gán mới được (thuê bao đã gán có thể giữ).
- `GET/PUT /api/v1/admin/subscriptions/{id}/addons` — gán (thay cả tập), số lượng 1–20, tối đa 20 dịch vụ.
- Ghi nhật ký: `addon.create`, `addon.update`, `addon.assign`.
- Giao diện: Gói dịch vụ → tab "Các dịch vụ bổ sung". Không hiển thị mã tenant.

## Hoàn tác
Đặt `ESC_PANEL_ADDONS` về trống/0 và khởi động lại API: hạn mức quay về đúng theo gói ngay lập tức, dữ liệu gán vẫn được giữ.

## Đã kiểm thử / chưa kiểm thử
- Có: kiểm tra tích hợp MariaDB (quyền Admin, trùng mã, số lượng, cờ tắt = chỉ gói, cộng dồn, ngừng cấp, trần cột), kiểm tra giao diện.
- Chưa: đo tải của câu truy vấn hạn mức có thêm subquery khi có rất nhiều thuê bao; chưa chạy trên máy chủ thật. Không đụng Agent/IIS — chỉ là số liệu hạn mức trong cơ sở dữ liệu.
- Lưu ý: hạn mức "đã dùng" đã vượt sau khi gỡ dịch vụ sẽ chỉ chặn tạo mới, không xóa dữ liệu hiện có.
