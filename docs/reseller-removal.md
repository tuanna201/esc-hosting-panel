# Reseller removal (design only, not implemented)

The Resellers page shows the Plesk confirmation ("Bạn có chắc muốn gỡ bỏ tài khoản đại lý … cùng toàn bộ của họ gói dịch vụ, khách hàng và thuê bao không?"), but **"Có, gỡ bỏ" is disabled and no API call exists**. Nothing is deleted.

## Why it is blocked

Removing a reseller means removing every customer tenant assigned to it, and with them subscriptions, IIS sites, databases, files and backups. That is the same destructive path as subscription removal, multiplied by the number of customers, so it must not be a single synchronous request.

## Proposed design (needs the owner's approval before any code)

1. `POST /api/v1/admin/resellers/{accountId}/removal` (Admin only, MFA recent) creates a *scheduled removal request* instead of deleting. The reseller account is disabled immediately and its sessions revoked (reuses the existing enable/disable endpoint behaviour).
2. The request fans out into one subscription-removal job per subscription, using the scheduled slow-deletion executor already approved for subscriptions (no backup, slow, audited). Customers that share a tenant with a non-reseller account are skipped and reported, never deleted.
3. When every child job has finished, the reseller account and its tenant assignments are removed in one transaction.
4. The UI sends the same typed confirmation as the dialog, lists the customers and subscriptions that will go, and shows per-job progress. A cancel is possible until the first child job starts.

Until this exists, an administrator who wants a reseller gone can disable it (Đình chỉ) or convert it to a customer.
