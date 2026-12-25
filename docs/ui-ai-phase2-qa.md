# ESC Hosting Panel – Phase 2 review (19/12/2026)

Scope: Windows Server 2016 only. Development branch, no production or merge approval. Existing provisioning, quotas, authentication, IIS, backup/restore, SSL, placement and Agent mTLS remain unchanged.

## Release notes

- Windows Agent sends optional process and network extensions on existing authenticated telemetry. No schema migration. Old Agent/snapshots remain compatible.
- Top 40 readable processes ordered by working set; PID, process name, working set and cumulative CPU seconds only. Inaccessible or exited processes are skipped. No kill, path, command line, account name or environment collection. Validated against bounds, distinct PIDs, finite/nonnegative values; latest snapshots only, not stored in history. Tenant metrics redact both process and network extensions. Admin fleet retains current data; historical network counters retain existing 7-day retention.
- Network RX/TX are cumulative byte counters for up active non-loopback/non-tunnel interfaces. Not bandwidth quota or rate. Counters may reset or overlap across virtual interfaces. No new dependencies. CPU/RAM and aggregate fixed disk history charts; process/network data hidden if receipt time is older than 120 seconds or invalid.
- Selected-tenant dashboard (not fleet-wide tenant inventory) reads the existing website/backup/SSL/subscription GET APIs. Page size 20, maximum 4 concurrent site-detail reads. Page/token/tenant changes cancel stale reads. Partial failures show unknown. Quota flags use existing quotaState; no quota enforcement changes.
- SSL status: most recent recorded issued certificate expiry by hostname, 30-day warning; no live binding test. Backup: ready, 64-hex manifest and unexpired retention, latest date ≤ now. Seven-day review threshold is informational, not plan SLA; not proof of restore or full coverage. Missing data shown separately. Existing server Alert Center retained; site alert views are not persisted or emailed.
- System dark-mode preference and responsive tables; no Plesk assets copied.

## QA

Local: npm test (12 tests), Vite build, mock browser smoke (1440/768/390/320, multi-site status, process list/network, no writes other than mock login/logout). GitHub CI required for .NET compilation and disposable integration tests. Core tests cover legacy telemetry, duplicate PID, invalid numbers and redaction; Fleet HTTP tests cover authenticated process/network snapshots, history redaction and invalid telemetry rejection.

### Acceptance gate (not yet run)
- Windows Server 2016 isolated VM: install/restart Agent, verify W3SVC/WAS and mTLS, compare readable process working set against Task Manager; check access-denied and exited processes, network counter reset, no sensitive fields in API/DB history.
- Confirm tenant endpoint redaction and customer forbidden response for admin fleet; legacy agents still report CPU/RAM/disk. Check no regression in backup/restore and quota enforcement.
- Test >20 real sites, expired SSL, expired backup retention, unauthorized/failed detail APIs, tenant switch while reads active. Verify time zone/UTC and deployment policy; no background writes.
- Remaining: configurable thresholds, server-side scheduled cross-site inventory, rate sampling, unified persisted alert/email delivery, explicit theme override and accessibility review. No production deployment before approved acceptance.
