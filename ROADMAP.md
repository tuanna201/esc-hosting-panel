# ESC Hosting Panel — UI, monitoring and AI roadmap (2026-12-19)

This roadmap extends [development progress](docs/development-progress.md). Base: development/v1.0-production-agent (4b68ba02). All changes are on a review branch only; no production deployment, no Plesk migration, no new Windows versions. Windows Server 2016 remains the only live acceptance target. The supplied Plesk screenshot is a functional reference, not a visual-copy specification; ESC uses its own design.

| ID | Requirement | Stage / release gate |
| --- | --- | --- |
| UI-01 | Responsive layout, role-filtered search, contextual help, VI/EN | Phase 1; keyboard, 320/768/1440px QA |
| UI-02 | Home dashboard: real API, registered websites, quota flags, backups, SSL links, server resources | Phase 1; distinguish unknown, stale, and healthy; no fake status |
| UI-03 | Auto-read on entry; sole eligible server selection; no automatic writes | Phase 1 catalog and selected-site reads; preserve explicit auto/multiple choice and tenant scope; validate real-data and manual-read race scenarios in Phase 2 |
| UI-04 | Conditional MFA field; optional TOTP and recovery access preserved | Phase 1; production must require MFA, no account enumeration; confirm via existing auth smoke |
| MON-01 | Fleet auto-read, history chart and alert center | Phase 1; use existing API; data timestamps and error states |
| MON-02 | Process list, network I/O, disk/CPU/RAM charts | Phase 2 implemented in review branch: top 40 readable processes by RAM, cumulative CPU seconds/network bytes, disk history; admin-only, no command lines or kill; Windows 2016 acceptance pending |
| OPS-01 | SSL expiry dashboard, last backup per site, quota drill-down | Phase 2 implemented: paginated 20 sites per selected tenant, up to 4 simultaneous GETs; metadata only, 30-day SSL/7-day backup review, unknown states and quota flags. Scheduled inventory and opt-in per-plan Disk/Bandwidth warning thresholds implemented in review; restore proof and live acceptance remain pending |
| OPS-02 | Release notes, notification center, dark mode, responsive data grids | Phase 2: system dark mode, scrollable tables, existing server Alert Center retained, release notes; persistent server-level site alerts and opt-in SMTP outbox implemented; live email delivery not yet accepted |
| AI-01 | MCP Connection settings and client guides | Phase 3; status display only until service exists; separate credentials |
| AI-02 | Remote MCP + OAuth, scopes, consent, audit, tool catalog | Phase 3; read-only MVP; see technical design |
| AI-03 | AI discovery (SEO/GEO/AEO, public docs, llms.txt) | Phase 3; publish only verified features/URLs, no secrets; no guarantee of AI search inclusion |
| APP-01 | WordPress Toolkit (Windows IIS/PHP/MySQL) | Phase 4; one-click with site/database/backup, staging and rollback; disposable Windows acceptance |
| APP-02 | Laravel / Node.js Toolkit | Phase 4; Windows-compatible runtimes; supported versions, reverse proxy, worker identity; no arbitrary execution |
| APP-03 | Extensions Manager | Phase 4; curated signed allowlist, security review, no arbitrary uploaded executable |
| QA-01 | Build, RBAC/mTLS, backup/restore, IIS/SQL, VM reboot, installer/signing | Before any release; existing acceptance gates still apply |

## Implementation order
1. Prepare separate original ESC UI and test pure navigation rules. No backend business-state changes.
2. Harden scoped list loading and server telemetry; extend existing monitoring and backup APIs only where read-side data is missing. No auto-replay of jobs, no restore/purge behavior changes.
3. Build MCP behind disabled-by-default staging config. Start read-only and validate account, tenant and scopes. No reuse of admin credentials as MCP token.
4. Add toolkits behind independent capability gates; Windows Panel remains IIS-only. ESC VibeHost is independent PaaS; do not install Linux/Docker on the Windows Panel to implement PaaS.

## Acceptance gates
- Existing CI + new Node tests. Local environment may not include .NET/npm dependencies; record actual results.
- Browser QA after build: all navigation entries, authentication-required/optional/recovery, one/multiple/no enabled servers, responsive and keyboard focus, bilingual pages.
- Log out or switch tenant while a read is in flight: no previous tenant's data; server authorization always authoritative.
- On isolated Windows Server 2016 snapshot: agent/SSL/backup restore including checksum and rollback, IIS/SQL, FSRM, services after reboot; no customer data.
- Explicit user approval and signed installer, security review and rollback before production. No automatic release/merge.

Phase 1 evidence: [UI/AI QA](docs/ui-ai-phase1-qa.md).

### Phase 2 follow-up
- Agent samples network interface counters over one second; rates unknown on interface changes/reset, optional old-agent fields.
- Scheduled admin alert inventory reuses SSL renewal window, backup schedule cadence, quota state and existing server policy. New reason starts a new incident; existing SMTP transport stays opt-in. No tenant-specific email delivery or independent plan warning threshold yet.
- Acceptance: disposable Windows Server 2016 only; never replace production services for test deployment.
