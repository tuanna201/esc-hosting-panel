# Customer removal

Approved by the owner (2026-12-26, "ok" to the Plesk gap proposal). Built on the reseller removal engine (docs/reseller-removal.md): same tables, same worker, same pacing, no backup. **Default OFF.**

| Setting | Effect |
|---|---|
| `ESC_PANEL_CUSTOMER_REMOVAL=1` (API/panel) | enables `POST /api/v1/admin/customers/{id}/removal`. Needs the subscription removal worker (`ESC_PANEL_SUBSCRIPTION_REMOVAL` not `0`). Independent of `ESC_PANEL_RESELLER_REMOVAL`. |
| `ESC_PANEL_SUBSCRIPTION_DATA_DELETION=1` + `ESC_AGENT_SUBSCRIPTION_DATA_DELETION=1` | existing switches. Without both, only database records and access are removed; files, databases and backups are kept and wait. |

No migration: the reseller removal tables are reused; a `customerRoot` item marks a customer removal (audit actions `customer.removal.requested|completed|cancelled|needs_attention`).

## Flow

1. **Request** (admin only; typed customer username; fresh authenticator code while MFA is on; not from a login-as session). One transaction: the customer login and its sub-users are disabled and their sessions revoked at once; one item is recorded per subscription of every tenant that goes.
2. **Which tenants go.** Every tenant the customer login belongs to, except a tenant that another customer owner also belongs to (kept; only this customer's link goes). The reseller or administrator that owns the customer does not count as sharing.
3. **Blocking rules.** `409` when the flag is off, a removal is already active, or a provisioning job or website operation is active on a subscription that would be removed. `404` when the target is not a customer owner (a reseller, an administrator or a sub-user cannot be removed here). `400` when the typed username does not match.
4. **Worker.** The existing paced subscription removal handles each subscription (removeIis then purgeData, one at a time, slow).
5. **Finish.** One transaction deletes the customer login and its sub-users, and removes every account link (including reseller and administrator links) to the removed tenants so they leave every list. Tenants and cancelled subscription rows stay as history. Partner API keys of removed tenants are disabled.
6. **Cancel** is possible only until the first subscription has been handed to the removal queue; it re-enables the logins.

While a removal is active, re-enabling the customer or its sub-users is refused (`409`).

## API

- `GET /api/v1/admin/customers/removal-support` → `{enabled, mfaRequired, dataDeletion}`
- `GET /api/v1/admin/customers/{id}/removal` → `{enabled, mfaRequired, preview, status}`
- `POST /api/v1/admin/customers/{id}/removal` `{confirm:true, confirmUsername, totpCode}`
- `POST /api/v1/admin/customers/{id}/removal/cancel`

## UI

Customers list: select ONE customer, "Gỡ bỏ". The dialog shows what happens to each tenant, the totals, and asks for the typed username (and code). It shows progress and a cancel button. Selecting several customers shows a note to pick one at a time. With the flag off it is a read-only preview.

## Not covered

No backup is made. Data deletion stays off until both switches above are set. Roll out with the flag unset, then try a fixture customer first.
