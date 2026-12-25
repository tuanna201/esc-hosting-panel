# ESC Hosting Panel — Windows-only architecture

## Current Alpha baseline (2026-12-09)
See [README](../README.md) and [VM tests](vm-test.md) for lab evidence. Browser → central API → MariaDB jobs/audit → Windows agent. Experimental JWT/RBAC and remote agent features are disabled by default; API and test mTLS are loopback-bound. Job contract includes tenant, server, platform, version, status and lease; expired leases are not blindly replayed.

README records successful VM lab IIS pool/directory ACL/site creation, HTTP 200 and cleanup on Windows Server 2016, durable local lab journal, SQL Server 2017 adapter smoke tests (manual cleanup; not wired to API/worker), and MSI LocalService install/run/uninstall. These are reported lab results, not independently verified production capabilities. Agent mTLS under Windows Service, remote transport, certificate rotation/revocation, tenant isolation on real sites, automatic recovery, full IIS lifecycle and database provisioning remain incomplete. Existing local safeguards stay enabled until separately reviewed production replacements pass tests.

## Target architecture (proposed)
```mermaid
flowchart TD
  U[Admin / Reseller / Customer] --> W[Vue 3 web panel]
  W --> A[Central .NET API]
  M[member.esc.vn / Partner API] --> A
  A --> D[MariaDB control metadata / jobs / audit]
  X[Windows Agent A] <-->|mTLS| A
  Y[Windows Agent B] <-->|mTLS| A
  X --> I[IIS / NTFS / PHP / ASP.NET]
  Y --> J[IIS / NTFS / PHP / ASP.NET]
  X --> S[Customer SQL Server / MySQL / MariaDB]
  Y --> S
  X --> B[Backup storage]
  Y --> B
  G[Isolated GitHub build worker] --> A
```

Multiple Windows servers; Windows Server 2016/2019/2022/2025 are candidate compatibility targets subject to support and tests. Linux hosting, Linux agent and Linux-specific components are out of scope. Existing platform field may remain for backward compatibility; no business code changes in this PR.

## Control and trust boundaries
- Central API owns identity, tenant authorization, packages, quota reservation, service lifecycle, server selection and durable jobs. MariaDB is control metadata; agents must not access it directly. Customer DBs are separate.
- Agent outbound authenticated channel using mTLS; bind cert identity to server, validate chain/EKU/revocation, enroll and rotate securely. Each server has scoped jobs; do not trust user-supplied tenant or server IDs. Protect agent service identity and isolate privileged operations from customer workloads.
- Per-site IIS app pool identity, NTFS ACL, path canonicalization/reparse defenses, independent DB credentials, quota enforcement. Validate on real multi-tenant VM workloads. Windows capabilities determine which limits are enforced versus merely measured.
- Durable job idempotency, leases, reconciliation and compensating actions; uncertain outcomes require inspection, not automatic replay or recursive deletion. Auditable state transitions; no secrets in logs.
- User HTTPS, safe bootstrap, MFA, revocable sessions, rate limits and key management. Production exposure blocked until security gate passes.
- Backup encrypted/offsite, validated restore and recovery drills; monitoring and alerting with least-privilege telemetry.
- GitHub App and verified webhooks; isolated nonprivileged build environment, artifact verification and promotion, scoped deployment credentials; no build code in central API or privileged agent.
- Member integration is asynchronous; external service identity, idempotency, signed events and reconciliation. Contract is pending confirmation.

## Release plan
See [roadmap](../ROADMAP.md) and [implementation plan](implementation-plan.md). Security and recovery gates precede production. Do not infer support from build results or a single lab VM.
