# Website Retention / Restore / Purge (v0.3 lab)

## Scope and guarantees

This is a **fail-closed manual-review workflow**, not an unattended data-deletion feature.
No scheduled task may purge customer data by age alone. The current API does not execute
physical restoration, file deletion, database drops, or certificate removal.

After the Windows Agent confirms IIS site/application-pool removal, the database
transaction sets `hosting_websites.deprovisioned_utc` and inserts `website_retention`
with `state=retained` and `retain_until_utc = UTC_TIMESTAMP(6) + 30 days`.
Migration 036 backfills older verified deprovisions using their original timestamp.
The customer-facing website inventory retains ownership and audit history.

## State transitions

- `retained -> reactivation_requested`: tenant member request; **requires manual
  IIS + content + database + certificate validation** before any future reactivation.
  This action only records intent, and does not flip `deprovisioned_utc`.
- `retained -> purge_requested`: authenticated **Admin** with exact typed
  `PURGE <site-guid>`; auditable request, no data removal.
- `purge_requested -> purge_approved`: **different authenticated Admin**,
  after the retention expiry, with exact typed `APPROVE PURGE <site-guid>`.
  This remains manual review. There is no executable purge endpoint or worker.
- `purge_requested/purge_approved -> retained`: Admin cancellation with
  `CANCEL PURGE <site-guid>`. Any downstream executor must re-check state
  under a database lock before every irreversible step.

`reactivate` requires `REACTIVATE <site-guid>`. State changes and audit events
are committed within one transaction. Cross-tenant access is denied; inactive or
revoked sessions are denied. Retention status is accessible only within the
authenticated tenant, with a strict `no-store` header.

## Future gated executor requirements (not implemented)

1. Separate restore workflow: verify subscription entitlement, storage layout,
   NTFS ownership, IIS naming, host ownership, SQL/db existence and credentials,
   snapshot/backup checksum and site binding conflicts. Create on a staging host
   first. Require explicit cutover approval and verified HTTP checks.
2. Purge preflight: all active jobs, transfers, backups/restores and migration
   activity quiescent, no legal hold, retention expired, two independent admins,
   fresh short-lived authorization, customer ownership and backup export complete.
3. Purge as **independent, idempotent journaled stages**: file quarantine;
   verify no reparse points and verified subtree ACL; database deprovision only
   after exact database ownership checks; delete certificates only if no other
   IIS binding/site references them; backup/object-storage cleanup only when
   storage keys are uniquely owned and retention policies permit it.
4. After every stage, verify results and persist evidence + audit. On
   timeout, partial commit or uncertain ownership: `needsAttention`; never
   blindly retry or recursively delete.
5. Never use a single generic API call to remove all four data classes.
   Per-class approvals and independent operator-visible outcomes are required.

## Manual QA checklist

- Successful deprovision creates exactly one retention row, preserving
  files/database/backups/certificate and applying a 30-day clock.
- Re-running the completion endpoint with an expired/used lease cannot
  change or extend retention.
- Migration backfills earlier deprovisioned sites without changing existing
  retention rows.
- Tenant A cannot access tenant B's status or request actions.
- Reseller/Customer cannot request or approve purge.
- Requester cannot approve own purge; a different Admin cannot approve
  before expiration.
- Confirmations with wrong case, site ID, or spelling are rejected.
- Purge approval changes metadata only; no physical deletion occurs.
- Re-activate request changes metadata only; IIS remains absent.
- Cancelled purge invalidates its prior approval.
- Deprovision and purge state are isolated from ordinary backup
  retention/cleanup; no customer data is deleted by schedule expiry.

No build, integration test or physical IIS test is claimed by this document.
