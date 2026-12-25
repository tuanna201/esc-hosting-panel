# ESC Hosting Panel — Windows Edition Roadmap

Scope approved 2026-12-09: Windows hosting only, multiple Windows servers. Linux agents, Linux web servers and Linux hosting are out of scope for 1.0. No business-code changes are part of this planning PR.

Current baseline: 0.1.0 Alpha; see [README](README.md). Lab results are not production certification. Existing job platform fields may remain for compatibility; no Linux implementation is planned.

## Milestones (proposed 28-week baseline)
| Release | Weeks | Deliverable / exit gate |
|---|---|---|
| v0.2 | 1–4 | Identity, sessions, tenant isolation, secure remote agent and durable jobs; security tests pass |
| v0.3 | 4–10 | Windows hosting core; IIS site lifecycle, PHP/ASP.NET, SSL, files, scheduled tasks and redirects tested |
| v0.4 | 9–14 | SQL Server and MySQL/MariaDB adapters, backup and verified restore |
| v0.5 | 12–17 | Multi-server placement, quota enforcement, monitoring and scoped firewall |
| v0.6 | 15–21 | Admin/Reseller/Customer, packages, member billing and service lifecycle |
| v0.7 | 19–24 | Migration, partner API and isolated GitHub deployment |
| v0.9 | 24–27 | Beta, security review, load/upgrade/recovery testing |
| v1.0 | 28 | Production approval, signed installers, runbooks and support readiness |

Week windows overlap only when dependencies and staff capacity allow. Estimate assumes five full-time staff (lead, backend, Windows/IIS, frontend, QA/DevOps); dates and capacity are not commitments. Windows Server 2016/2019/2022/2025 are compatibility targets subject to vendor lifecycle, runtime compatibility and actual tests. No unsupported OS/runtime may be offered as production-supported.

## Backlog and governance
See [implementation plan](docs/implementation-plan.md) for 19 module IDs, scope, dependencies and acceptance gates. Track each as a GitHub issue; use release prefixes until GitHub milestones can be created. Do not confuse completed CI with end-to-end qualification. Feature branches, reviewed PRs, tests, migration notes and rollback plans are required. Do not expose Alpha or disable lab safeguards to accelerate deployment. No production launch until all critical security and recovery gates pass.

## First sprint
Threat model; tenant/RBAC test matrix; durable session design; agent identity, enrollment and revocation; provisioning reconciliation; compatibility matrix; update documentation. Confirm member.esc.vn API contract before implementation. No production secrets or customer data in tests.
