# Development progress and acceptance checklist

Branch: `development/v0.3-windows-hosting`. Updated: 2026-12-10.

Production deployment and physical customer purge require acceptance. Windows
Server 2022/2025 testing is deferred. “Implemented” and “live accepted” are
separate states.

| Stage | Implementation / portable evidence | Remaining live acceptance |
| --- | --- | --- |
| v0.3 hosting / FSRM / GitHub deployment | Existing adapters and queues; textual ID compatibility and affected DB read paths fixed; real DB tests cover plans, subscriptions, quota inventory, storage and schedules | IIS/FSRM hard-limit writes, NTFS isolation, runtime/FTP/task behavior and deployment rollback on disposable Windows |
| v0.4 backup / retention | Original artifact SHA-256 plus embedded manifest comparison with retained files, before/after tree evidence, renewed leases, service conflict checks and replay denial | Live artifact transport, reactivation staging and crash recovery; cutover/purge execution remains gated |
| v0.5.1 monitoring | Seven-day minute history, common health evaluator, admin fleet/history UI; Core, DB and HTTP tests | Real Windows telemetry and service behavior |
| v0.5.2 groups / maintenance / capacity | Group policy labels and editor, maintenance pause, resource thresholds, reserved-site counts; DB tests | Load/FSRM tests on actual hosts |
| v0.5.3 selection | Automatic assignment, tenant scope, subscription pinning, locked current capacity read and idempotent retry; concurrent two-tenant DB tests | Sustained allocation and recovery under real host failures |
| v0.5.4 agent lifecycle | Public certificate enrollment/rotation, expiry, permanent revoked-pin rejection, all-queue quarantine, optional isolated remote management; actual loopback HTTP/mTLS tests with two agents and reused TLS connections | Two-VM remote Windows service, CRL availability, key ACLs and rotation during actual IIS work |
| v0.5.5 migration | Correct source artifact namespace, restore staging, explicit application verification and source-preserving rollback Stop; DB state-machine tests | Files/database migration between real hosts, application review and rollback verification |
| v0.5.6 alerts / email | Durable incident/ack/resolution, recurrence, outbox, optional STARTTLS worker and UI; DB lease/replay tests | Configured lab SMTP delivery. No email was sent by tests |
| v0.5.7 integration | Core + MariaDB + two-agent HTTP/mTLS CI, MariaDB 10.11/11.8 matrix | Live Windows multi-server acceptance; 2022/2025 deferred |

## Evidence recorded in this session

- GitHub run 48437687346 passed API/Agent compilation, Core tests and frontend
  build; its log was inspected.
- First MariaDB CI exposed an existing generated-key expression that depended on
  `PAD_CHAR_TO_FULL_LENGTH`. Reproduced on a local disposable MariaDB 10.11.15.
  Corrected through separately hashed compatible DDL plus migration 045, retaining
  the original migration files/checksums and interrupted-step rejection.
- Core and release builds run locally. Data, fleet and HTTP/mTLS suites passed on
  a fresh real MariaDB 10.11.15: authorization, concurrent reservation, history,
  certificate revocation/expiry, eight-queue quarantine, backup storage/schedule
  reads, migration provenance/review/rollback, retained-proof renewal/conflicts,
  email uncertainty/replay and actual TLS certificate rotation.
- MySqlConnector 3 text/GUID mapping and reader lifetime bugs were found through
  those tests and corrected in the panel connection/read paths.
- Implementation commit `f90b5f3a3325dfec9369ae9ae61e78b821ff2687` passed
  GitHub build run [48440858677](https://github.com/tuanna201/esc-hosting-panel/actions/runs/48440858677)
  and database/HTTP matrix run [48440858672](https://github.com/tuanna201/esc-hosting-panel/actions/runs/48440858672)
  on MariaDB 10.11 and 11.8. All three job logs were inspected.
- Follow-up regression checks also cover expired physical-cleanup/export leases:
  no automatic replay, no expired success report, and parent-state quarantine.
  Private remote-peer allowlists now support multiple lab agents. Final follow-up
  CI passed in [48441240960](https://github.com/tuanna201/esc-hosting-panel/actions/runs/48441240960)
  and [48441240957](https://github.com/tuanna201/esc-hosting-panel/actions/runs/48441240957)
  (MariaDB 10.11/11.8).

- SSL callback regression reproduced issuance with an expired lease before the
  fix. Issuance and both failure writers now require a live lease and active
  phase; NULL expiry and repeated callbacks are rejected. Renewal scheduling
  and enabling automatic SSL preserve quarantined work for review.
- Local Release API/Agent builds, Core, Data, Fleet and HTTP/mTLS suites passed
  after the SSL fix on fresh disposable MariaDB 10.11.15. SSL tests cover all
  three active phases, expired/NULL leases, wrong server/token, valid issuance
  and failure, recovery, and renewal/enable replay denial. No ACME, SMTP or IIS
  execution was performed. CI for this follow-up is pending.

## Outstanding acceptance gates

- [ ] Two disposable Windows Server 2016/2019 lab hosts with IIS, FSRM, databases
      and lab certificates; no customer data.
- [ ] Windows service enrollment, public-key replacement/revocation, CRL checks
      and remote queue operation with real host isolation.
- [ ] Live backup/restore checksums, retained-tree proof, migration staging,
      application verification, source-preserving rollback and crash recovery.
- [ ] Optional lab SMTP delivery with externally supplied credentials.
- [ ] Separate acceptance before production or any physical customer purge.
- [ ] Windows Server 2022/2025 tests: deferred by user request.
