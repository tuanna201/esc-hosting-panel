# ESC Hosting Panel & ESC VibeHost — functional and interface design supplement

Date: 2026-12-19. Development specification, not a claim of deployed capability.

## Shared UX
ESC branding: cobalt/dark blue navigation, original card layout, Vietnamese/English, compact mobile drawer, clear breadcrumb and role-aware search. Auto-read data only; explicit confirmation for operations. Show real metrics with source/time, empty/error/loading states and refresh; never treat API liveness as IIS readiness. Show tenant context and authorization; select single enabled server if no explicit choice. Provide contextual guidance for each screen; preserve MFA/recovery and do not weaken server authentication.

## Existing Windows Panel
Reuse IIS provisioning queues, Fleet API and historical telemetry, quota state, SSL, backups/checksum/leases, partner API and action audit. No new service execution in Phase 1. Later dashboard aggregate certificate expiry, latest *verified* backup, quota flag, alert severity. Scope on server and tenant; bounded page sizes, no fan-out across every tenant. Process summary uses Windows Agent with PID/name/CPU/memory; no command line or secrets; Admin only. Changes gated by capability and lab policy.

## MCP
Phase 1: honest planned status on Home; no placeholder endpoints advertised as live. Phase 3 implement official SDK remote Streamable HTTP on HTTPS; integrate ESC IdP/OAuth with PKCE, resource and authorization metadata, audience, expiry, revocation, scope and server-side tenant/project checks. Separate API tokens from browser session. Read-only tools list projects/sites, view status/quota/metrics/redacted log. No secret or unrestricted filesystem/terminal/process access. Explicit approval for deploy, changes with cost, production restores or DNS; idempotency, audit correlation and queue lease. Test wrong tenant/token, revocation, expired session, prompt injection from tool data and errors. Client setup guides for supported versions of ChatGPT/Codex/Claude/Cursor/Gemini/Antigravity; portal fallback. Do not assume each client supports remote MCP.

## ESC AI Hosting – Vibe Coding Hosting
Independent service/control plane and backend. Keep WordPress/PHP/Laravel/MySQL, PostgreSQL, Node.js, Python, Git, Docker, persistent storage, SSL, backup/restore, AI build-log assistant, CLI/MCP, billing integration. Support template workflows with health checks and staging; dedicated build sandbox and tenant isolation. Do not mix Linux PaaS worker with Windows IIS agent. Product IDs and commercial pricing already agreed: VibeHostStarter 133200/59,000 VND/month; VibeHostStandard 133300/119,000; VibeHostPro 133400/199,000. No change to published quotas/prices without verification. Retain independent product roadmap; adapt shared design only after source access.

## Discovery
Verify canonical ESC product page, docs, MCP endpoint and API before publication; merge robots/sitemap/llms.txt rather than overwrite existing unrelated content. Provide machine-readable public docs, bilingual connection guides, OpenAPI, supported technology/version matrix, and OAuth discovery. No credentials, private tenant data or untested endpoints. GEO/AEO success measures correct brand/source discovery separately from actual authenticated client actions. No guarantee of third-party agent discoverability.

## Testing
Unit tests: navigation RBAC filtering, server selection, unknown metrics, auto-read scope. Browser tests: 320/768/1440px, hidden optional code and mandatory MFA, recovery, focus/menu/search, no body overflow, tenant switching and sign-out during requests, no extra writes. Backend CI and Windows Server 2016 VM acceptance required; no production rollout.

## Phase 2 implementation checkpoint

ESC Hosting Panel review branch adds optional read-only process/network metrics with admin-only visibility, historical disk view, bounded tenant-scoped SSL/backup review, quota flags and system dark mode. See [Phase 2 release notes and QA](ui-ai-phase2-qa.md). This does not imply VibeHost runtime or product deployment; VibeHost source requires independent review and regression testing. Scheduled inventory and persisted notification delivery remain planned, not production-ready.
