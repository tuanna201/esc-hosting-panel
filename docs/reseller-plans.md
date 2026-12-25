# Reseller plans (Gói dịch vụ đại lý)

A reseller plan caps and permits a whole reseller account, the way Plesk reseller plans do. It is separate from a hosting
plan, which sizes one subscription. Admin-only: `GET/POST /api/v1/admin/reseller-plans`, `PUT/DELETE .../{planId}`,
`PUT /api/v1/admin/resellers/{accountId}/plan`. Tables: `reseller_plans`, `reseller_plan_links` (migration 054).

## Limits (empty = unlimited)
Customers (tenants owned by the reseller), subscriptions, websites, domains (all hostnames of live websites), databases,
FTP/SFTP accounts, disk (MB) and traffic (MB per month). Disk and traffic are the measured values from `website_resource_usage`.
There is no mail data in the panel, so there is no mail account limit.

## Where they are enforced (one transaction, link row locked)
| Action | Check |
|---|---|
| Assign or move a customer to the reseller | customers |
| Create a subscription in a reseller tenant; move a subscription into one | subscriptions |
| Create a website | websites, permission "create websites" |
| Reserve an alias or subdomain | domains, permission "manage domains" |
| Create a database | databases, permission "manage databases" |
| Create an FTP/SFTP account | FTP accounts, permission "manage FTP" |

Overuse policy: **block** refuses a new item at the limit, and refuses every new item while measured disk or traffic is above
the plan. **notify** lets items through; the reseller page shows used / limit with the overuse in red.
Permissions bind only the reseller's own session (login-as is that session too). Admin sessions are never blocked by
permissions, but limits still apply to them when the policy is block.
A reseller without a plan is unlimited, as before.

## Changing a plan
`PUT .../resellers/{id}/plan` with `dryRun:true` previews and writes nothing. A plan below what the reseller already uses is
allowed (as in Plesk) only with `confirmOveruse:true`; existing resources stay, new ones are refused. A plan in use cannot be
deleted or disabled. Migration 054 turns each hosting plan assigned with migration 053 into a `legacy-…` reseller plan that
keeps its website cap; `reseller_plan_assignments` is no longer read.

## Not done
Add-on services (still disabled tab), mail accounts, and per-reseller customization of a plan.
