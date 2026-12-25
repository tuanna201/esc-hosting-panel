# Changing a subscription's owner ("thay đổi người đăng ký")

Status: DB-level change implemented, **OFF by default** (`ESC_PANEL_SUBSCRIPTION_OWNER_CHANGE=1` turns it on). Nothing on a server is moved.

## Why a catalog-only move is enough
Checked in code: everything on the Windows server is keyed by subscription or site id, not by tenant.

| Resource | Keyed by | Moves with owner change? |
|---|---|---|
| NTFS folders | `<private root>/subscriptions/<subscriptionId>/sites/ESC_<siteId>` (layout 2, `ManagedStorageLayout`) | No move needed |
| IIS site / app pool and its identity | `siteId` (`IisPoolCreateStep.PoolName`) | No change |
| FTP/SFTP logins and ports | `access_id` / `site_id` | No change |
| Databases (`escd_<id>`, `escu_<id>`) | `database_id` | No change |
| Backups, SSL orders, retention, usage | `site_id` | No change |
| Panel catalog | `hosting_subscriptions.tenant_id`, `hosting_websites.tenant_id`, `provisioning_jobs.tenant_id` | **Updated in one transaction** |

Legacy layout 1 sites (shared private root) are refused: they need the existing storage migration first.

## What the API does
`POST /api/v1/admin/subscriptions/{id}/change-owner` `{tenantId, confirm:true}` (admin only; `GET .../owner-change` reports whether it is enabled). One transaction, audited as `hosting.subscription.owner.changed`.

Refused (409 `owner_change_<reason>`):
- `disabled`: flag off. `removing`: removal queued. `externalLinked`: subscription mapped to an external billing/member system (that mapping would go stale).
- `busy`: queued/leased provisioning job, website, backup or file operation, or in-flight hosting migration.
- `legacyLayout`, `sameOwner`, `tenantNotFound`.
- `nameConflict`: the new owner already has a website with the same name (`UNIQUE (tenant_id, site_name)`).
- `serverNotAssigned`: the new owner is not assigned (`tenant_servers`) to a server hosting the subscription's sites.

Tenant isolation holds: only the admin can call it, and afterwards the old tenant no longer sees the websites (every query joins on `tenant_id`).

## Rollback
Run the same call with the old tenant id (rows are only re-pointed). Nothing on disk or in IIS changed, so there is nothing else to undo.

## Not covered / needs the person's approval before enabling in production
- Customer accounts of the old owner lose access to the websites immediately; the panel does not notify anyone.
- Reseller plan limits (`reseller_plan_assignments`) are not re-checked for the new owner's reseller.
- Member/partner API clients bound to the old tenant keep pointing at it.
- FTP/DB logins and passwords are unchanged; the new owner may want them rotated.
- Moving physical folders to another server or layout is out of scope (use hosting migration).
