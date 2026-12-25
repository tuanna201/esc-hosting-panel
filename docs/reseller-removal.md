# Reseller removal

Approved by the owner (2026-12-25). Implemented behind its own switch; **default OFF**.

| Setting | Effect |
|---|---|
| `ESC_PANEL_RESELLER_REMOVAL=1` (API/panel) | enables `POST /api/v1/admin/resellers/{id}/removal` and the reseller removal worker. Needs the subscription removal worker (`ESC_PANEL_SUBSCRIPTION_REMOVAL` not `0`). |
| `ESC_PANEL_SUBSCRIPTION_DATA_DELETION=1` + `ESC_AGENT_SUBSCRIPTION_DATA_DELETION=1` | existing switches (docs/subscription-removal.md). Without both, only database records and access are removed; files, databases and backups are kept and wait. |
| `ESC_PANEL_REMOVAL_STEP_DELAY_SECONDS`, `ESC_PANEL_REMOVAL_GRACE_MINUTES` | existing pacing and optional grace before the first step (reused). |

Migration `062_reseller_removal.sql` (numbers are sequential: 058 SSL notices, 059 SSL upload, 060 FTP accounts, 061 password email).

## Flow

1. **Request** (Admin only; typed reseller username; fresh authenticator code while MFA is on; not usable from a login-as session). One transaction:
   - the reseller and every customer login that goes with it are disabled, all their sessions and trusted devices revoked (immediate loss of access);
   - one item is recorded per subscription, per removed tenant, per skipped tenant and per customer login;
   - audit `reseller.removal.requested`.
2. **Which customers go.** A reseller's customers are the tenants assigned to its account.
   - A tenant that another **reseller or administrator** is also assigned to is *kept*: only this reseller's link is dropped (shown as "giữ lại" in the dialog, never deleted).
   - A customer login that belongs only to removed tenants is deleted at the end; a login that also belongs to a kept tenant only loses the removed tenants' links.
3. **Blocking rules.** Refused with `409` when: the flag is off; a removal for this reseller is already active; a provisioning job or website operation is queued/running on any subscription that would be removed; the typed username does not match (`400`); the target is not a reseller (`404`).
4. **Worker** (same 15 s tick as the subscription worker). Each pending subscription is handed to the existing paced subscription removal (`removeIis`, then `purgeData`; no backup; slow; one subscription at a time). Busy subscriptions are retried with growing delay (20 attempts, then `needsAttention`). Items follow the subscription removal states: done / waiting for data deletion / failed.
5. **Finish.** When every subscription is handed over and finished, or only waiting for data deletion, one transaction deletes the customer logins, the reseller, their tenant assignments, plan link/assignment and contact profile, and disables partner API keys of the removed tenants. Audit `reseller.removal.completed`. Tenants and cancelled subscription rows stay as history. A failed subscription removal ends the request in `needsAttention` (manual follow-up; the accounts stay disabled).
6. **Cancel** (`POST …/removal/cancel`) is possible only until the first subscription has been handed to the removal queue; it re-enables the accounts that were enabled before.

While a removal is active, re-enabling the reseller or its customer logins is refused (`409`).

## API

- `GET /api/v1/admin/resellers/removal-support` → `{enabled, mfaRequired, dataDeletion}`
- `GET /api/v1/admin/resellers/{id}/removal` → preview (tenants, counts) and the latest removal status
- `POST /api/v1/admin/resellers/{id}/removal` `{confirm:true, confirmUsername, totpCode}`
- `POST /api/v1/admin/resellers/{id}/removal/cancel`

## UI

Resellers page "Gỡ bỏ" (list and detail): the dialog lists every customer tenant with what will happen, the totals, and needs the typed username (and code). It shows progress and a cancel button. One reseller at a time. The customer-scope "Gỡ bỏ" button stays locked: the design covers customers only as part of a reseller, there is no API for removing a single customer.

## Not covered

No backup is made (owner decision). Data deletion stays off until both switches above are set. Production rollout: deploy with the flag unset, test on a fixture reseller first.
