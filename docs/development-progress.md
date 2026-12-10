# ESC Hosting Panel — development acceptance checklist

Branch: `development/v0.3-windows-hosting`. Updated: 2026-12-10.

This checklist distinguishes implementation from executable evidence. Production
release and customer data deletion require acceptance. Windows Server 2022 and
2025 testing is deferred by request; cross-platform builds are not substitutes.

| Stage | Implementation and remaining acceptance work |
| --- | --- |
| v0.3 site services / FSRM / GitHub deployment | Existing implementation; real IIS/FSRM quota and rollback tests remain on disposable Windows hosts. No physical customer purge is enabled. |
| v0.4 retention / backup verification | Existing leased artifact verification, renewal, retained-file checksum comparison and staging helpers. End-to-end reactivation, destructive purge and crash recovery remain gated for acceptance. |
| v0.5.1 monitoring history / health | Seven-day minute samples, admin history API, fleet health reasons and monitoring UI. Build/core validation recorded below. |
| v0.5.2 groups / maintenance / capacity | Opt-in group policies, admin policy editor, reservation counts include queued and uncertain jobs. Maintenance pauses new reservations; existing hosting continues. |
| v0.5.3 automatic selection | `serverId=auto`, assigned servers only, subscription pinning, locked capacity recheck, idempotent retry. UI supports automatic selection. Multi-server DB tests pending. |
| v0.5.4 enrollment / rotation / remote | Existing admin public certificate registration/revocation and remote lab gates. Certificate expiry metadata, permanent revoked-pin registry and transactional quarantine across all eight leased queues added. Disposable MariaDB integration tests added; live remote Windows service validation pending. |
| v0.5.5 migration | Existing backup-based target provisioning/database mapping/restore. Artifact provenance fixed, explicit application verification gate and source-preserving rollback Stop workflow added; DB contract tests added. Live Windows acceptance pending. No DNS cutover or source removal is authorized. |
| v0.5.6 alerts / email | Durable server health alerts, acknowledgement, deduplicated outbox, optional TLS SMTP worker and admin UI implemented. Sending is off by default. Uncertain SMTP results require review and are never auto-replayed. |
| v0.5.7 integration | Dedicated Linux/MariaDB CI added for multi-server selection, concurrency, RBAC, rotation, queue quarantine and alert deduplication. CI result pending. Live Windows service/IIS/FSRM testing remains separate. |

## Evidence — fleet health and UI

- Frontend dependency installation and Vite release build passed locally.
- API/Core tests and frontend build passed locally. GitHub run 48437687346 passed API/Agent compilation, Core tests and frontend build. Logs inspected.
- Health calculation rejects stale/future receipt times, missing metrics, stopped
  IIS services, maintenance and exhausted configured capacity. The same evaluator
  is used by automatic placement and the admin fleet view.
- Never infer successful IIS work from a queued job, a successful compile, or
  synthetic telemetry in a test database.

## Integration findings

- First new MariaDB CI run 48438338480 exposed an existing generated-column DDL
  compatibility error before integration assertions. This is an unresolved
  migration blocker; no migration checksum has been bypassed or reset.
- Migration error messages now identify the failed migration.
- Migration artifact source and target identities are separated, avoiding
  target-ID lookups for bytes still stored under the source namespace.
