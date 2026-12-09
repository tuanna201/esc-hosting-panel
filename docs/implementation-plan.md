# Windows-only implementation plan

Approved scope: 19 Windows modules; no Linux hosting. Baseline is Alpha 0.1.0. This document describes proposed work, not implemented functionality.

## Delivery rules
- Batch full functional, integration and VM acceptance tests at the end of each development stage rather than after every small change. Keep essential security checks, review and existing CI intact. Resolve blocking defects before progressing or releasing; never deploy unverified changes to production.
- v0.2 security is a release gate: HTTPS, safe account bootstrap, MFA, revocable sessions, RBAC, agent enrollment/rotation/revocation, durable job reconciliation, protected audit and secret storage. Retain existing loopback and lab guards until production equivalents are tested.
- Use central API (.NET), Vue 3, MariaDB control-plane metadata, Windows Worker Service and IIS/NTFS. Agents authenticate with mTLS; no direct control DB access. Customer databases separate from control database.
- Develop in feature branches; require review, unit/integration/VM tests, negative tenant tests, safe migration and rollback documentation. No untrusted customer code on control plane or privileged agent.
- Five-person estimate, 28 weeks; confirm team availability, API contract and OS/runtime matrix. A release cannot pass on calendar alone. Basic server registry required in v0.2 before full placement v0.5; package/quota groundwork may start before full v0.6. Scope of legacy Windows versions subject to security support and verified compatibility.

## Module backlog

### WIN-01 — Website, domain, subdomain (v0.3)
- Scope: IIS lifecycle, aliases, binding ownership, document roots and DNS integration contract.
- Dependencies: SEC foundation; WIN-07 initial registry only (v0.2).
- Acceptance: Create/update/suspend/delete test sites; reject duplicate bindings and cross-tenant access; reconcile interrupted jobs.

### WIN-02 — Automatic SSL (v0.3)
- Scope: ACME HTTP/DNS challenge, renewal, imported certs, SNI, HTTPS redirect.
- Dependencies: WIN-01.
- Acceptance: Issue and renew using staging; prove domain ownership; protect keys; failure preserves existing binding.

### WIN-03 — PHP versions and ASP.NET (v0.3)
- Scope: Per-site FastCGI, supported PHP versions, ASP.NET Framework/Core, runtime inventory.
- Dependencies: WIN-01.
- Acceptance: Two isolated sites use different supported PHP versions; ASP.NET smoke tests; runtime change rollback.

### WIN-04 — File Manager and FTP/SFTP (v0.3)
- Scope: Tenant-scoped file operations, archives, SFTP/FTPS accounts; no plaintext FTP by default.
- Dependencies: WIN-01; SEC.
- Acceptance: Reject traversal, reparse points, cross-tenant access and archive bombs; transfer tests and quota checks.

### WIN-05 — Scheduled Tasks (v0.3)
- Scope: Windows Task Scheduler, tenant identity, allowed commands, logs, timeout.
- Dependencies: WIN-01; SEC.
- Acceptance: Run under tenant identity; reject privilege escalation; timeout and audit verified.

### WIN-06 — Redirect and error pages (v0.3)
- Scope: IIS redirect/rewrite, custom error pages, validation.
- Dependencies: WIN-01.
- Acceptance: 301/302 and 403/404/500 verified; reject unsafe paths and invalid rules.

### WIN-07 — Multiple Windows servers (v0.5)
- Scope: Registry, capabilities, mTLS enrollment, placement, maintenance and health.
- Dependencies: SEC foundation; initial registry in v0.2.
- Acceptance: Two or more Windows agents tested; offline/maintenance servers not selected; revoked cert denied.

### WIN-08 — CPU, RAM, disk, bandwidth (v0.5)
- Scope: Metering, capability-based limits, disk quotas and usage reconciliation.
- Dependencies: WIN-07; WIN-01.
- Acceptance: Measure and test enforceable limits; distinguish reporting-only limits; no cross-tenant accounting.

### WIN-09 — SQL Server and MySQL/MariaDB (v0.4)
- Scope: DB/user lifecycle, least privilege, encrypted secrets, import/export.
- Dependencies: SEC; WIN-07 basic registry.
- Acceptance: Create/read/write/restore with tenant-only permissions; failure reconciliation; no admin credential disclosure.

### WIN-10 — Backup and restore (v0.4)
- Scope: Consistent site/database snapshots, encryption, offsite storage, retention and restore.
- Dependencies: WIN-01; WIN-09.
- Acceptance: Restore verified on alternate Windows host; corruption detected; tenant boundaries and retention tested.

### WIN-11 — Firewall and IP blocking (v0.5)
- Scope: Scoped Windows Firewall and IIS IP restrictions, allowlists, audit and rollback.
- Dependencies: WIN-07; SEC.
- Acceptance: Reject unauthorized rules; preserve management connectivity; rollback tested.

### WIN-12 — Monitoring and alerts (v0.5)
- Scope: Agent heartbeat, CPU/RAM/disk/network, services and alert deduplication.
- Dependencies: WIN-07.
- Acceptance: Detect offline agent and threshold breach; notification delivery and recovery verified.

### WIN-13 — Admin, Reseller, Customer (v0.2)
- Scope: Identity, RBAC, tenant membership, MFA, session revocation, audit; dashboards completed v0.6.
- Dependencies: Existing experimental auth.
- Acceptance: Cross-tenant tests, disabled account, revoked session, MFA and reseller boundaries verified.

### WIN-14 — Hosting packages and quota (v0.6)
- Scope: Versioned packages, subscriptions, atomic quota reservation and enforcement.
- Dependencies: WIN-08; WIN-13.
- Acceptance: Concurrent requests cannot exceed quota; package change and downgrade policy tested.

### WIN-15 — member.esc.vn integration (v0.6)
- Scope: Versioned API contract, service ID mapping, signed callbacks and reconciliation.
- Dependencies: WIN-14; WIN-16; confirmed member API contract.
- Acceptance: Sandbox contract tests; duplicate and out-of-order events reconciled; no credentials in logs.

### WIN-16 — Automatic provision, suspend and unsuspend (v0.6)
- Scope: Asynchronous service lifecycle, renew/change/terminate, idempotency and safe retention.
- Dependencies: WIN-01; WIN-09; WIN-14.
- Acceptance: Duplicate provision creates one service; suspend/unsuspend preserves data; termination guarded and audited.

### WIN-17 — Hosting migration (v0.7)
- Scope: Preflight, mapping, file/database copy, verification, cutover and rollback from supported sources.
- Dependencies: WIN-01; WIN-09; WIN-10.
- Acceptance: Test representative migration with checksum, DB validation and rollback; no destructive source action.

### WIN-18 — Partner API (v0.7)
- Scope: Scoped credentials, OpenAPI, rate limits, webhooks and tenant authorization.
- Dependencies: WIN-13; WIN-16.
- Acceptance: Contract tests, credential revocation, rate limits, replay protection and cross-tenant rejection.

### WIN-19 — GitHub Deployment (v0.7)
- Scope: GitHub App, repository/branch selection, isolated build, artifact promotion, logs, secrets and rollback.
- Dependencies: WIN-01; WIN-04; WIN-13.
- Acceptance: Private repo deploy via verified webhook; build untrusted code in isolated nonprivileged worker; redacted logs and rollback.

## Release gates
- v0.2: security threat model, TLS, certificate lifecycle, least privilege, session revocation and tenant isolation on actual test tenants.
- v0.3: IIS end-to-end create/change/suspend/delete, HTTPS and isolated file/runtime/task execution on supported Windows matrix.
- v0.4: DB lifecycle and restore drills with measured recovery time and data loss.
- v0.5: multi-host capacity, quota concurrency, telemetry and safe firewall changes.
- v0.6: member sandbox event replay, billing reconciliation and complete role dashboards.
- v0.7: migration/rollback and untrusted build isolation, partner API contract testing.
- v0.9: independent security review, load tests, upgrade and failure recovery; pilot only after approval.
- v1.0: no unresolved critical/high security defects, signed installer, documented operational handover and approval. Proposed targets (not measured): 99.9% panel uptime, daily backup/RPO <=24h, RTO <=2h for agreed size, P95 reads <500ms at defined load; 50 agents/10,000 sites in load test.

## Member contract (proposed)
Member owns payment, commercial expiry and order state; panel owns resource state. Authenticate service identity, scope each service to tenant, use idempotency key and durable external service ID, async job status, signed callbacks and periodic reconciliation. Exact routes, credentials, event schema and sandbox need confirmation by member team. Never store production secrets in repository.

## Operational decisions pending
Confirm supported Windows/SQL/PHP lifecycle matrix, IIS FTP/FTPS vs Windows OpenSSH SFTP, DNS provider API, secret store, backup target/retention, GitHub build sandbox, production deployment topology and actual staffing. No Linux feature work is planned. Preserve existing platform field for compatibility until a separately reviewed schema change is necessary.
