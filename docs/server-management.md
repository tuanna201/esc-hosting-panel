# Server management (admin only)

Pages under **Công cụ & Cài đặt → Quản lý máy chủ**: overview, services, tasks & backup, logs, notifications.
They are visible and callable only for an active **Admin** session; customers and resellers never get them, and no page has a Tenant field.

| Page | Data | Writes |
| --- | --- | --- |
| Overview | Fleet telemetry: CPU, RAM, disks, uptime (new `uptimeSeconds`), health, key services | none |
| Services | Agent telemetry `serviceCatalog` merged with the fixed allow-list (`ServerServiceCatalog`) | queued start/stop/restart, **off by default** |
| Tasks & backup | Backup storage of the server, open backup/SSL alerts | none (links to Backup, Migration, Job recovery) |
| Logs | `audit_events` (latest 200), filter by group/outcome | none |
| Notifications | Alert center / alert email status from environment settings, recipient masked | none |

## Service control (restricted)

* API: `ESC_PANEL_SERVICE_CONTROL=1`; Agent: `ESC_AGENT_SERVICE_CONTROL=1` (and the production execution flags, or the lab gate `ESC_AGENT_LAB_SERVICE_CONTROL=DISPOSABLE_VM_ONLY`). Unset means read-only.
* Allow-list in code, no free-form names or commands: `W3SVC` (start, restart only — never stop, because the panel runs behind IIS) and `FTPSVC` (start, stop, restart). Everything else, including `WAS`, database services and the Agent, is read-only.
* The administrator retypes the service name; the API checks it again. One open command per server. The Agent claims it under a 3-minute lease (queued commands expire after 10 minutes), calls the Windows service API for that exact name and reports the resulting state.
* Audit rows: `server.service.<action>.<service>` (queued, by the administrator) and `server.service.complete` (by the server id).
* Migration `056_server_service_commands.sql` (the runner requires gapless numbers; it follows 054 reseller plans and 055 Plesk import) creates `server_service_commands`. Rolling back the panel leaves the table unused.

Firewall, Windows updates and reboot remain **Sắp có** (planned, not implemented).

## Admin IP allowlist (default off)

Set `ESC_PANEL_ADMIN_IP_ALLOWLIST` on the API service to a list of IPv4/IPv6 addresses or CIDR ranges (comma, semicolon or space separated). When set, every `/api/v1/admin/*` request from another address gets 403 and an `admin.ip-allowlist` audit entry; customer sign-in and tenant APIs are untouched. An invalid entry stops the API at startup. Unset the variable and restart the service to switch it off. It is environment-only so it cannot be changed (or locked out) from the web UI.

The address checked is the socket peer. If the API sits behind a local reverse proxy (peer is loopback), also set `ESC_PANEL_ADMIN_IP_TRUST_FORWARDED=1` to use the last `X-Forwarded-For` hop. Not yet tested behind the production proxy: confirm your own address is listed before enabling, and keep Remote Desktop access to edit the environment.

## DNS check (read-only)

The Domains page has a "Check DNS" link per domain. The API resolves A/AAAA for the hostname (4 second limit, 30 requests per minute, admin only) and, if `ESC_PANEL_DNS_EXPECTED_IPS` lists the public addresses of the hosting servers (comma separated), says whether the domain points to them. It never writes DNS. DNS and mail remain with an external provider by decision; DNS records are not edited here.

## DNS record hints (customer, read-only)

`GET /api/v1/tenants/{t}/websites/{s}/dns-hints` returns the records a customer should create at their own DNS provider for a website's primary domain: A/AAAA to the server addresses in `ESC_PANEL_DNS_EXPECTED_IPS` (the same list the admin DNS check compares against), plus a `www` CNAME for a bare two-label domain. It is shown under the SSL tool of the website. DNS and mail stay external: the panel never writes DNS and suggests no MX/SPF/DKIM records. Without `ESC_PANEL_DNS_EXPECTED_IPS` the customer sees a note that the administrator has not set the server IPs.
