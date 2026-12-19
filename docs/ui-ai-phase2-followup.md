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

## Phase 2 — plan warning follow-up (candidate)

Migration 047 adds two independent warning percentages (0 disables; 1–100 enables). Existing rows and old create clients default to off. Old update clients omitting the fields preserve settings. Only the existing Admin plan write path changes them; no quota enforcement, suspension, automatic writes, or external email configuration is changed.

Alert Center evaluates only active, assigned subscriptions, enabled plans and succeeded non-deprovisioned websites. The sum of fresh (15 minutes, up to 2 minutes clock skew) samples is a lower bound; a warning can be emitted even with partial data if that bound reaches the threshold. Missing/stale samples generate a distinct incomplete-usage reason. Bandwidth uses the current UTC month only; this is based on agent-reported usage, not an independent traffic meter. Alerts remain aggregated by server.

Disposable integration tests cover migrated defaults, customer denial, invalid input, legacy update preservation, exact thresholds, stale data, prior month, recovery, disabling, recorded SSL and failed backup lifecycle. Real email and actual restore remain separate acceptance gates.

Deployment gate: verify CI and disposable DB first, back up database and binaries, apply all checksum-verified migrations with an authorized DBA connection (not the application credentials), verify completed migration 047, then deploy matched binaries/UI. Keep warnings disabled until the administrator explicitly configures each plan. Existing schema/backup must be recoverable; never downgrade migrations by hand. No VibeHost or customer production rollout.

### Operator-only migration tooling
The Windows acceptance ZIP includes a separately hashed `DatabaseMaintenance/Panel.DatabaseBootstrap.exe` (not installed as a service or in the lab MSI). After verifying the candidate and taking a protected, verified database dump, stop API writers (including IIS and service API) and Agent while leaving MariaDB running. An authorized administrator runs:

```powershell
& "$candidate\DatabaseMaintenance\Panel.DatabaseBootstrap.exe" --upgrade-existing "$protectedDbaConnectionFile" "$candidate\Api\db\migrations"
```

The command requires a local protected DBA connection file for the existing production-named pilot schema; it rejects the app user, missing/unsupported schemas, and incomplete migrations. It does not write secrets or create accounts. Inspect migration state on any nonzero exit; never blindly rerun an interrupted DDL. Verify every hash and actual DB migration before starting the matched services. This is a pilot-only manual maintenance command, not an automatic deployment from CI.
