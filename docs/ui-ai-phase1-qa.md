# UI and AI roadmap implementation — Phase 1 QA

Date: 2026-12-19. Base: development/v1.0-production-agent. Review branch: development/ui-ai-dashboard-20261219.

## Implemented
- ESC-branded responsive dashboard with real tenant website/subscription reads; admin fleet and alerts; current CPU/RAM/disk samples and timestamps. No fabricated IIS readiness.
- Latest backup metadata and latest ready backup with manifest for a single-site tenant; latest recorded issued SSL order per hostname (single-site tenant, no live binding validation); links for per-site management. Broader tenant aggregation remains Phase 2.
- Fleet automatically loads, selects sole fleet server, shows CPU/RAM history from existing samples. Placement selection chooses one enabled server only when no explicit selected/auto option remains.
- Role-aware navigation search, bilingual per-page help, mobile backdrop, existing sidebar, conditional TOTP field, explicit optional authenticator control and recovery login. Health metadata reflects existing require-MFA/sign-in-only policies; server auth semantics unchanged.
- Auto-read catalog/jobs, admin accounts/tenants/servers/audit, session list, plans/member mappings, migrations/partner clients. On site-scoped pages, the catalog loads automatically; selecting a site triggers scoped GET for backup/database/files/transfer/redirect/tasks/GitHub config. No automatic mutation. Operations that require explicit selection/confirmation remain explicit.
- MCP planned state only; no public endpoint or credentials. Remaining roadmap items are not represented as implemented.

## Tests executed
- npm ci, npm test (8/8), npm run build: success.
- Chromium mock browser smoke: all admin menu pages at widths 1440, 768, 390, 320; no body horizontal overflow; optional and required TOTP UI, login/logout, home data, backup/SSL metadata, navigation search, sole enabled server selection, monitoring. Only mocked login/logout are non-GET; the mock never contacts real ESC APIs.
- Run browser smoke with local Playwright + Chrome/Chromium + Python 3 installed: `cd src/Web && npm ci && npm run build && CHROMIUM_PATH=/path/to/chromium node tests/browser-smoke.cjs`. Test is optional and not a Windows acceptance replacement.
- Prior code commit 8f3c5e71 passed GitHub Actions [build/Core/frontend](https://github.com/tuanna201/esc-hosting-panel/actions/runs/50480525024), [MariaDB/mTLS](https://github.com/tuanna201/esc-hosting-panel/actions/runs/50480525040). The final follow-up commit starts its own CI; check that result separately.
- No local .NET runtime; no real Windows/IIS/SQL/backup restore test, service restart, deployment, production changes, or Plesk migration.

## Remaining work
Follow ROADMAP.md. Live Windows Server 2016 acceptance, complete real-data browser scenarios (large tables, stale reads/manual requests, customer/reseller permissions, MFA recovery, backup/restore), full accessibility audit and security review are required. Multi-site aggregation, process/network telemetry, OAuth/MCP, WordPress/Laravel/Node.js toolkits and extension management are future phases, not completed at this checkpoint. VibeHost source repository not accessible; independent solution v1.2 updated separately.
