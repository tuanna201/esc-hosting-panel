# Multi-server development and acceptance

The fleet implementation remains behind experimental authentication and the lab
transport boundary. It must not be deployed to production before acceptance.

## Monitoring and placement

Admin routes:

- `GET /api/v1/admin/servers/fleet`
- `GET /api/v1/admin/servers/{serverId}/history?hours=24` (1–168 hours)
- `PUT /api/v1/admin/servers/{serverId}/placement-policy`

Policies contain `group`, `maintenance`, `maxSites`, `minFreeDiskBytes`,
`maxCpuPercent`, `maxMemoryPercent`. The Monitoring screen edits them and displays
health reasons and history. Group membership is a policy label. Automatic
placement considers only tenant-assigned servers, respecting subscription server
pinning. `serverId=auto` selects by occupied website count then server ID, with a
locked final eligibility check. This is not a disk reservation guarantee; FSRM
still enforces subscription disk writes. Metrics must be received within 120
seconds. Queued and uncertain provisioning jobs consume capacity.

Maintenance pauses new website reservations; it does not stop customer sites.
It does not suspend all worker queues or imply emergency host shutdown.

## Certificate lifecycle

The existing admin public-DER certificate endpoint performs CA/EKU/validity checks.
It records expiry and replaces the certificate pin atomically with server disable,
telemetry reset and quarantine of all eight leased queues. The old pin is recorded
in a permanent revocation registry and cannot be registered again. New work and
completion require the active pin and unexpired certificate metadata.

No private key is uploaded. Enrollment is administrator assisted; replacing a pin
interrupts leased jobs and requires review, then explicit activation. This is not
an unattended CSR issuance/renewal service. Remote QA defaults to telemetry-only under existing CRL/remote lab gates.
Optional job execution requires `ESC_PANEL_REMOTE_AGENT_EXECUTION=DISPOSABLE_VM_ONLY`
on the API and `ESC_AGENT_REMOTE_EXECUTION=DISPOSABLE_VM_ONLY` plus
`ESC_IIS_LAB_CONFIRM=DISPOSABLE_VM_ONLY` on the agent. All existing per-operation
lab gates still apply; remote physical backup cleanup remains denied. Live Windows service enrollment, key permissions,
CRL reachability and rotation must be tested on connected disposable hosts.

`POST /api/v1/admin/jobs/recover-expired` quarantines expired leases across the
provisioning, website, file, database, backup/restore, deployment, retention-proof
and SSL queues. Each transition is audited. It never automatically retries an
uncertain write. Repeated recovery is bounded to 100 jobs per queue per call.

## Migration staging, verification and rollback

A cloned backup now keeps `artifact_site_id` and `artifact_backup_id`: reads use
the source storage namespace while writes use the target site/database identity.
Clones do not own source bytes and cannot be exported or physically cleaned by
the generic backup-retention worker. Source backups stay held while a migration
has not been rolled back/cancelled. No source deletion or DNS/binding transfer is
part of this workflow.

Restore completion advances to `awaitingVerification`. An administrator records
application checks on the staging hostname using
`POST /api/v1/admin/migrations/{id}/verify` with `{ "note": "..." }` (10–1000
characters). This is an explicit application-review attestation, not proof from a
synthetic HTTP probe. Only then is the migration `succeeded`.

`POST /api/v1/admin/migrations/{id}/rollback` queues Stop on a quiescent target.
It does not delete anything. State is `rollingBack` until Agent confirms Stop;
then `rolledBack`. An uncertain Stop becomes `needsAttention`. Rollback is refused
when target operations are active or uncertain. The source remains available
throughout. Hostname/DNS cutover remains outside this development scope.

## Alert Center and email

`ESC_PANEL_ALERT_CENTER=1` enables periodic evaluation (60 seconds). Admins view
`GET /api/v1/admin/alerts` and acknowledge using
`POST /api/v1/admin/alerts/{id}/acknowledge`. Only one active incident exists per
server. Resolution and acknowledgement are distinct; acknowledgement does not
clear health problems. New incidents create one outbox row. No email is sent by
default, and no SMTP service is started in integration tests.

To enable optional lab delivery configure all of:

- `ESC_PANEL_ALERT_CENTER=1`, `ESC_PANEL_ALERT_EMAIL=1`
- `ESC_PANEL_ALERT_SMTP_HOST`, `ESC_PANEL_ALERT_SMTP_PORT` (default 587)
- `ESC_PANEL_ALERT_FROM`, `ESC_PANEL_ALERT_TO` (one fixed administrator recipient)
- optional `ESC_PANEL_ALERT_SMTP_USER`, `ESC_PANEL_ALERT_SMTP_PASSWORD_FILE`

Delivery requires STARTTLS with normal system certificate validation. Do not use
implicit TLS port 465 with this worker. Passwords use the existing protected-file
secret source. Resolved/acknowledged pending messages are cancelled. A sending
lease or SMTP failure has an uncertain outcome and is never automatically resent.
Review `needsAttention` rather than risking duplicate messages.

## Validation boundaries

Linux CI compiles API and the Windows Agent target, runs Core tests, builds Vue
and runs MariaDB contracts on disposable localhost databases. Fleet fixtures use
synthetic telemetry and job results; they do not assert IIS, application or
filesystem success. Windows Server 2019/2022/2025 tests are deferred. Live IIS/FSRM,
NTFS isolation, remote service mTLS, crash recovery and SMTP delivery still require
appropriate disposable hosts and configured credentials.

## MariaDB generated-key compatibility

Original migrations 001–044 were not rewritten. Fresh database setup uses the
reviewed deterministic-padding DDL in `db/migrations.variants`, recording its
execution checksum separately from the original source checksum. Migration 045
normalizes existing generated keys using `RTRIM`. The runner rejects changes to
either checksum and still stops on interrupted markers. Both directories are
part of the local build bundle.

All panel connections explicitly use `GuidFormat=None` so textual CHAR(36) IDs
remain strings with MySqlConnector 3. This preserves existing store contracts
including scalar results, rather than relying on connector default conversions.

## Remote peer allowlist and abandoned backup operations

`ESC_PANEL_AGENT_ALLOWED_IPS` accepts 1–32 distinct private IPv4 peers (comma
separated); `ESC_PANEL_AGENT_ALLOWED_IP` remains the single-peer compatibility
option. Configure one or the other, and never include the bind address. The
agent listener still rejects every user/admin route.

Expired cleanup/export leases are never marked successful or automatically
requeued by polling. The audited admin recovery endpoint quarantines them,
including backup/export parent state. Completion and upload finalization reject
expired tokens, even after a transfer started. No physical deletion is performed
by the regression fixtures.

### SSL lease recovery

Certificate issuance and failure callbacks require the current lease token, an
active processing phase and a non-NULL expiry later than database UTC time.
Expired SSL work stays uncertain until the admin recovery action quarantines it.
Automatic renewal and enabling automatic SSL reuse/block on unresolved
`needsAttention` orders for the website or hostname; they do not create a new
issuance attempt. Review the actual IIS binding and ACME outcome before resolving
that order. Tests assert database authority and state transitions only.
