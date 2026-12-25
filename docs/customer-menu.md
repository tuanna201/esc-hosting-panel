# Customer menu (Plesk-style)

Customers and resellers see a flat group "Dịch vụ của tôi / My services": Website & Tên miền, Tệp, Cơ sở dữ liệu, FTP/SFTP, Sao lưu, Tác vụ định kỳ, Thống kê & Nhật ký. Admins do not see this group; they reach the same pages from a subscription's detail page, and keep "Sao lưu & Phục hồi" in the server group.

- Only navigation changed. Tenant scope still comes from the session/tenant picker and every API call stays tenant-scoped; the hidden Tenant field is untouched.
- Statistics uses the existing subscription usage API. Logs is a placeholder until the Windows Agent has a safe per-website IIS log read action.
- My Account shows used vs plan limit per active subscription. The usage API gained read-only plan limit fields (no migration).
- Tools & Settings is a grouped hub (Security, Services & Resources, Tasks & Backup, Notifications, API, Panel system); planned entries are disabled.
- "Back to admin" banner is left to the login-as work (PR 39).
