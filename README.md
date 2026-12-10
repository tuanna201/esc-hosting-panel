# ESC Hosting Panel — Windows development candidate

Development branch: `development/v0.3-windows-hosting`.
The panel remains a lab candidate. Production deployment and physical customer
purge require acceptance. Windows Server 2019/2022/2025 testing is deferred.

## Current implementation

| Area | Implemented behavior | Validation boundary |
| --- | --- | --- |
| Accounts / tenants | JWT, persistent sessions, RBAC, MFA/recovery, tenant authorization and audited changes | Portable Core and MariaDB authorization tests; production identity hardening still requires review |
| Hosting / v0.3 | Website operations/settings, PHP/ASP.NET capabilities, file/transfer/task adapters, SQL/MySQL/MariaDB queues, SSL staging, plans/subscriptions, FSRM aggregate quota, public GitHub deployment | API/Agent compile; DB contracts tested; live IIS/FSRM/NTFS/application tests need disposable Windows |
| Backup / v0.4 | Backup/restore, schedules, export tickets, remote storage configuration, retention requests, renewed artifact-proof leases and retained-file SHA-256 comparison | Artifact and retained-file comparison must both pass; proof never activates IIS or authorizes purge |
| v0.5.1 | Seven-day minute telemetry history, health reasons and admin monitoring screen | Server receipt time controls freshness; missing/invalid metrics fail eligibility |
| v0.5.2 | Server group labels, maintenance and capacity policies | Maintenance pauses new reservations; existing websites continue |
| v0.5.3 | `serverId=auto`, tenant assignment, subscription pinning, locked current capacity read, idempotent retries | Two-tenant concurrency tested against a real disposable MariaDB |
| v0.5.4 | Public certificate enrollment/rotation/revocation, expiry metadata, permanent revoked-pin registry, all-queue lease quarantine, optional isolated remote management | Two mTLS identities and rotation on reused TLS connections tested on Linux; remote Windows service and CRL testing pending |
| v0.5.5 | Backup-based staging with original artifact provenance, target application verification, source-preserving rollback Stop | Restore completion waits for admin verification; no automatic DNS switch or source deletion |
| v0.5.6 | Persistent health alerts, acknowledgement, incident deduplication, email outbox and optional STARTTLS SMTP | Email defaults off; uncertain deliveries never auto replay; SMTP is not contacted by tests |
| v0.5.7 | Core, MariaDB, multi-server and HTTP/mTLS integration CI | Synthetic job results do not prove IIS execution; live Windows integration remains an acceptance gate |

[Progress and acceptance checklist](docs/development-progress.md) ·
[Multi-server operation and configuration](docs/multi-server-development.md) ·
[Architecture](docs/architecture.md)

## Local development

Requires .NET 10 SDK, Node/npm and a disposable MariaDB for integration tests.
From `src/Api`, set a random development key of at least 32 characters in
`ESC_PANEL_DEV_KEY` and run `dotnet run --urls http://127.0.0.1:5000`.
From `src/Web`, run `npm ci` and `npm run dev`.

Authenticated features additionally require `ESC_PANEL_EXPERIMENTAL_AUTH=1`,
`ESC_PANEL_DATABASE` and `ESC_PANEL_JWT_KEY` (base64 of at least 32 random bytes).
Use the existing account bootstrap and DB guides; never commit credentials.
The ordinary API listener remains loopback-only. Remote QA agent transport is a
separate private-IP mTLS listener with explicit opt-in gates.

## Database migration integrity

Original migration files retain their checksums. MariaDB requires deterministic
padding in generated queue keys, so fresh application of affected migrations
uses files from `db/migrations.variants`. Their executed DDL has a separate
checksum in `schema_migration_variants`. Both source and execution checksums are
validated before later migrations. Migration 045 normalizes existing generated
keys without rewriting their recorded source hashes.

Distribute `db/migrations` and `db/migrations.variants` together. A changed
checksum or interrupted `applying` marker stops migration; inspect it before
retrying. Do not reset migration history or recreate an existing customer DB.

## Tests

- `dotnet run --project tests/Core.Tests --configuration Release`
- `npm ci --prefix src/Web` and `npm run build --prefix src/Web`
- DB tests require `ESC_PANEL_DISPOSABLE_DB=1` and `ESC_PANEL_TEST_DATABASE`
  pointing to `127.0.0.1:23316/esc_panel_test`.
- Run `tests/Data.Integration`, then `tests/Fleet.Integration`, then
  `tests/Fleet.HttpIntegration`. Build `src/Api` in Release before HTTP tests.
  Each full suite starts from a fresh, empty disposable database.
- `.github/workflows/fleet-integration.yml` runs MariaDB 10.11/11.8 and real
  loopback HTTP/mTLS tests. It performs no IIS writes or SMTP delivery.
- Windows QA: [VM guide](docs/vm-test.md), [site services](docs/site-services-lab.md),
  [FSRM / migration / deployment](docs/v0.3-fsrm-migration-github.md),
  [retention proof](docs/retention-executor-lab.md).

`installer/Build-Local.ps1` publishes API, frontend, Agent and both migration
directories. It is a development bundle, not a production rollout command.
