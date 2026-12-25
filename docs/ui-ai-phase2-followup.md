# Phase 2 follow-up – test candidate

Extends existing mTLS telemetry and Alert Center rather than introducing independent writes or schema migration. Admin-only network rates calculated over a one-second counter sample with monotonic timing and identical non-reset interface counters. Cumulative RX/TX still separate; old Agents show unknown rate. Agent sample frequency remains unchanged.

Alert service evaluates site metadata using the existing one-minute scheduler: SSL recorded issuance inside configured renewal window, enabled backup schedule overdue after 2 days (daily) or 8 days (weekly) including grace for newly configured schedules, latest failed backup per scope, and quota_state flags. Scope: active non-deprovisioned sites with succeeded provisioning (quota flags use active subscriptions). Backup metadata is not proof of restore, SSL metadata is not a live binding check. Server RAM/CPU/disk thresholds already configurable through placement policy; quotas are configured by hosting plan. No independent configurable per-plan warning percentage or tenant SMTP recipients in this change. Alert reasons are server-level, no site names in mail. New reason creates a new incident even if previous incident acknowledged. Existing opt-in SMTP outbox remains, with lease and uncertain-delivery protections.

Admin dashboard refreshes fleet/alerts every 30 seconds, never writes automatically. History is refreshed by explicit request. Filter open/resolved/all.

QA: local web tests and production bundle; CI Core, Fleet/HTTP and MariaDB gates. Windows acceptance must use independent directory, database and port with no production changes. No production rollout.
