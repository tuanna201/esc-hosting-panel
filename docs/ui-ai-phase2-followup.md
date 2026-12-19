# Phase 2 follow-up – test candidate

Extends existing mTLS telemetry and Alert Center rather than introducing independent writes or schema migration. Admin-only network rates calculated over a one-second counter sample with monotonic timing and identical non-reset interface counters. Cumulative RX/TX still separate; old Agents show unknown rate. Agent sample frequency remains unchanged.

Alert service evaluates site metadata using the existing one-minute scheduler: SSL recorded issuance inside configured renewal window, enabled backup schedule overdue after 2 days (daily) or 8 days (weekly) including grace for newly configured schedules, latest failed backup per scope, and quota_state flags. Scope: active non-deprovisioned sites with succeeded provisioning (quota flags use active subscriptions). Backup metadata is not proof of restore, SSL metadata is not a live binding check. Server RAM/CPU/disk thresholds already configurable through placement policy; quotas are configured by hosting plan. No independent configurable per-plan warning percentage or tenant SMTP recipients in this change. Alert reasons are server-level, no site names in mail. New reason creates a new incident even if previous incident acknowledged. Existing opt-in SMTP outbox remains, with lease and uncertain-delivery protections.

Admin dashboard refreshes fleet/alerts every 30 seconds, never writes automatically. History is refreshed by explicit request. Filter open/resolved/all.

QA: local web tests and production bundle; CI Core, Fleet/HTTP and MariaDB gates. Windows acceptance must use independent directory, database and port with no production changes. No production rollout.

## Real Windows Server 2016 pilot acceptance — 19 December 2026

Operator authorized a non-customer-data pilot on the existing Windows Server 2016 machine. Actual deployment source commit: `3646e9505a96b00285cbdc994c2d5521960a3230`. No schema changes and no production customer rollout.

- GitHub CI: Core/Data/API/Agent/frontend and Fleet integration (MariaDB 10.11 and 11.8) passed; Windows acceptance package and MSI payload validation passed; 703 files verified in the ZIP manifest, both runtimes 10.0.16. The ZIP (not the lab MSI) was applied to the existing service paths.
- Original binaries, IIS configuration, service environment and panel database dump were preserved locally before updating. First attempt correctly auto-rolled back because the IIS in-process config pointed at dotnet.exe for a self-contained package. Microsoft ANCM self-contained launch configuration was corrected to the local Api.exe with no DLL argument; all other public config retained. Second attempt rolled back on a PowerShell reserved-variable test script error. Third attempt completed with verified source/executable hashes and restored service health.
- API loopback and HTTPS public health both HTTP 200; hashed Vite JS served successfully. Both admin fleet and alerts endpoints deny unauthenticated requests (HTTP 403).
- Agent reported fresh telemetry (40 readable processes; non-null RX and TX rates; fixed disk). Recent DB history held network rate, with process list redacted. Existing inventory counts unchanged. IIS site HTTP 200, local SQL Server integrated SELECT 1 succeeds, MariaDB and API/Agent services running.
- Alert worker enabled on the API service; no recent warning events observed; SMTP deliberately disabled (no approved SMTP parameters). Test environment had no open alerts, so end-to-end live email and forced warning recurrence were not asserted. Automated disposable Fleet tests verify alert lifecycle.
- Remaining: authenticated browser checks with operator MFA; controlled SSL/backup/quota alert scenario and SMTP delivery; independent per-plan warning percentage; repeat full IIS/SQL backup/restore and reboot acceptance before release. No deployment to VibeHost.
