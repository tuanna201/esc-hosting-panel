# Subscription removal (paced)

Admin-only `POST /api/v1/admin/subscriptions/remove` `{subscriptionIds, confirm:true}` (UI: Subscriptions > Gỡ bỏ, with a required confirmation checkbox).

1. **Request** (one transaction per subscription): admin session, subscription locked, refused with `conflict` while jobs/operations are active, `alreadyRemoving` if a removal exists. The subscription is suspended, `removal_state='queued'`, and ordered steps are recorded: per website `removeIis` then `purgeData`. Audit: `hosting.subscription.removal.requested`.
2. **Pacing**: `SubscriptionRemovalService` runs one step of one removal per 15 s tick; after each step the next one waits `ESC_PANEL_REMOVAL_STEP_DELAY_SECONDS` (default 300). Only one removal runs at a time. `ESC_PANEL_REMOVAL_GRACE_MINUTES` (default 0) delays the first step. `ESC_PANEL_SUBSCRIPTION_REMOVAL=0` turns the worker off.
3. **removeIis** reuses the existing audited `removeIis` website operation (agent stops/removes the IIS site and pool, panel records deprovision + retention). Failed operations are retried up to 3 times with growing delay, then the removal becomes `needsAttention`.
4. **purgeData** (files, databases, FTP/SFTP accounts, backups, certificates) is recorded as `blocked` / `purge_executor_unavailable`. While data deletion is **off (default)** a removal ends in `waitingData` and the list shows "Đang xóa: chờ xóa dữ liệu". Nothing is deleted.

## Data deletion (OFF by default, no backup)

Two independent switches must both be on; deploying the code deletes nothing.

| Where | Setting | Effect |
|---|---|---|
| API / panel | `ESC_PANEL_SUBSCRIPTION_DATA_DELETION=1` | purge steps become runnable (also resumes removals parked in `waitingData`); enables `/agent/v1/subscription-purge/*` |
| Windows Agent | `ESC_AGENT_SUBSCRIPTION_DATA_DELETION=1` (plus production execution, or the lab gate `ESC_AGENT_LAB_SUBSCRIPTION_PURGE=DISPOSABLE_VM_ONLY`) | the Agent polls and executes purge leases |

Flow per website, after its `removeIis` step is done (strict step order; every finished step delays the next by `ESC_PANEL_REMOVAL_STEP_DELAY_SECONDS`):

1. The panel queues one `subscription_purge_operations` row (only if the site belongs to the removal's subscription and is deprovisioned) and the Agent of that site's server leases it (60 min). The lease lists exact recorded IDs/names: databases, FTP/SFTP logins, backup sets, certificates, hostnames. It is not leased while any other operation on the site is active.
2. The Agent re-checks that the IIS site/pool is gone, then deletes in order: FTP/SFTP accounts (only if the marker file proves the account belongs to this site), certificates (SHA-256 recorded for this site; all names inside the site's hostnames; not bound in IIS; skipped when another subscription shares it), databases (only `escd_<id>` / `escu_<id>` derived from the recorded database ID), backup sets (exact site+backup ID; migration clones that only borrow artifacts are not touched, and a set borrowed by another subscription refuses), then the site folder `ESC_<siteId>`.
3. File deletion never follows links: the private root and every parent down to the site folder, the folder and everything inside must not be symlinks/junctions/reparse points; otherwise nothing is deleted (`reparse_point*`). Only a direct child named `ESC_<32 hex>` of the layout parent is deletable; roots and shared parents are never deleted (empty `subscriptions/<id>/...` folders are removed only when empty, after the last site).
4. Every item is idempotent (`absent` when already gone), reported individually and audited (`hosting.subscription.purge.*`). Siblings of the site folder are snapshotted before and compared after (`siblings_changed` fails the step).
5. The panel marks resources deleted only for rows of that same website, then checks that nothing recorded for the website remains (`consistency_remaining`). A failed or expired step is retried up to 3 times with growing delay, then the removal becomes `needsAttention`. When all steps are done and a final subscription-wide check passes, the subscription becomes `cancelled`.

Tuning: `ESC_AGENT_PURGE_ITEM_DELAY_MS` (default 1000) pauses between items and every 200 deleted files. Backup deletion needs `ESC_AGENT_PRODUCTION_BACKUP_ROOT` (or lab equivalent); SFTP needs the existing sshd/key-root variables; databases need the existing MySQL/SQL Server connection variables.

To disable again, unset both variables: leased-but-unfinished operations expire and are never claimable.

While a removal exists, status and plan changes for that subscription are refused.
