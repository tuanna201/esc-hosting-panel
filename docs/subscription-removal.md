# Subscription removal (paced)

Admin-only `POST /api/v1/admin/subscriptions/remove` `{subscriptionIds, confirm:true}` (UI: Subscriptions > Gỡ bỏ, with a required confirmation checkbox).

1. **Request** (one transaction per subscription): admin session, subscription locked, refused with `conflict` while jobs/operations are active, `alreadyRemoving` if a removal exists. The subscription is suspended, `removal_state='queued'`, and ordered steps are recorded: per website `removeIis` then `purgeData`. Audit: `hosting.subscription.removal.requested`.
2. **Pacing**: `SubscriptionRemovalService` runs one step of one removal per 15 s tick; after each step the next one waits `ESC_PANEL_REMOVAL_STEP_DELAY_SECONDS` (default 300). Only one removal runs at a time. `ESC_PANEL_REMOVAL_GRACE_MINUTES` (default 0) delays the first step. `ESC_PANEL_SUBSCRIPTION_REMOVAL=0` turns the worker off.
3. **removeIis** reuses the existing audited `removeIis` website operation (agent stops/removes the IIS site and pool, panel records deprovision + retention). Failed operations are retried up to 3 times with growing delay, then the removal becomes `needsAttention`.
4. **purgeData** (files, databases, FTP/SFTP accounts, backups, certificates) is recorded as `blocked` / `purge_executor_unavailable`. No agent code deletes customer data yet, so a removal ends in `waitingData` and the list shows "Đang xóa: chờ xóa dữ liệu". When an agent executor exists, unblocking these steps lets the same worker finish: the subscription becomes `cancelled` with `removed_utc` set and disappears from lists.

While a removal exists, status and plan changes for that subscription are refused.
