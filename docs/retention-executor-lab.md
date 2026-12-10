# Retained website reactivation and purge staging (v0.3, laboratory only)

## What is implemented

- Migration `037_retention_execution_ledger.sql` persists one active execution per site and
  independent steps for `files`, `database`, `certificate`, and `backup`.
- A second administrator's purge approval creates a **preflight-only** execution
  plan with all four stages `pending`; approval **does not dispatch** a worker.
  Operator cancellation invalidates plans still in `preflight`.
- `RetainedWebsitePreflight.CaptureAsync` enumerates preserved files, rejects
  directory junctions, checks file/total byte caps, computes per-file SHA-256
  and a canonical manifest SHA-256 and checks IIS objects are absent.
- `RetainedIisReactivation.PrepareStoppedAsync` re-checks the retained snapshot
  checksum, rejects conflicting bindings, and creates a **stopped** IIS site
  and isolated app pool. It does not enable IIS hosting, enable the subscription,
  update the website catalog or renew SSL.
- `RetentionPurgeStaging.QuarantineFilesAsync` moves the verified retained
  website directory on the same volume into a pre-created quarantine directory,
  then recomputes and verifies every file checksum. The returned receipt supports
  a guarded rollback rename. No file is deleted.
- Database, certificate and backup purge steps are **blocked**, pending separate
  verified ownership and resource-specific engines. The UI and REST API still
  record requests only; no remote execution lease exists for these new classes.

## Mandatory gates before invoking local operations

The helpers are internal and not exposed as REST operations or registered in
an autonomous agent loop. They require disposable VM acknowledgement:

- `ESC_AGENT_LAB_REACTIVATE=DISPOSABLE_VM_ONLY` for file inspection.
- `ESC_IIS_LAB_CONFIRM=DISPOSABLE_VM_ONLY` as well to reconstruct IIS.
- `ESC_AGENT_LAB_PURGE_STAGING=DISPOSABLE_VM_ONLY` for quarantine staging
  (the reactivation inspection gate is also required by its preflight).

These environment flags are **not** substitute authorization. Before future
server-side dispatch the control plane must independently validate tenant and
site identity, active subscription, restore eligibility, no conflicting backups,
migration, deployment, FTP/tasks or SSL jobs, a verified long-lived backup,
storage ownership, host conflict and current short-lived lease. Never pass
paths or arbitrary hostnames directly from an end user to the agent.

## Read-only control-plane preflight

`GET /api/v1/tenants/{tenantId}/websites/{siteId}/retention/preflight`
(authenticated tenant member) now returns the retention state, a candidate
`ready` unexpired backup ID and its **set-level** manifest SHA-256, counts
of active website/backup operations, and machine-readable blockers.
The UI displays this result beside retention actions. The query requires a
successful files backup item with SHA-256 and a storage key, and no incomplete
items. **These are database metadata checks only**: the API never claims
that storage bytes, file-level manifests, database contents, or hashes have
been verified.

`readyForManualReview` is intentionally `false`, including when metadata
looks healthy, until the Agent artifact and all other work families are
checked. It must not be treated as an executor permit. No new agent lease
or destructive endpoint is exposed.

## Backup checksum compatibility

The retained-directory canonical SHA-256 used by
`RetainedWebsitePreflight` is **not automatically equal** to an existing
`hosting_backup_sets.manifest_sha256`. The existing backup manifest
represents a backup set containing multiple items and potentially databases.
Do **not** pass the set-level hash to `VerifyMatchesBackup`: it will fail
or, if bypassed, falsely imply backup verification.

Required end-to-end integration (not yet implemented):
1. Authenticate backup ownership and verify stored backup-set manifest;
2. Open the chosen files backup artifact through existing backup storage;
3. Verify artifact SHA-256 and embedded per-file manifest with the existing
   restore verifier, in a fresh staging directory;
4. Derive the canonical retained-file manifest hash from the independently
   verified artifact or create an explicitly signed, immutable snapshot receipt;
5. Compare the independently trusted result with a fresh
   `CaptureAsync` before creating IIS. Record hashes and source backup IDs
   in the database execution ledger.

Until these steps are implemented, `PrepareStoppedAsync` requires an
independently trusted expected snapshot digest and must not be remotely enabled.

## Purge stages / eventual production contracts

| Stage | Preparation | Verification | Irreversible operation |
|---|---|---|---|
| files | fixed-root quarantine rename | SHA-256 each file, path safety, exact ownership | **not implemented** |
| database | per-engine lock and verified exact DB ID | backups, sessions, tenant ownership | **not implemented** |
| certificate | scoped thumbprint inventory | check all IIS bindings and other consumers | **not implemented** |
| backup/object store | legal hold and export check | exact versioned object keys and checksums | **not implemented** |

Each future stage must use the ledger, maintain an evidence receipt,
re-check current authorization/retention/holds, and mark uncertainties as
`needsAttention`. Never retry an unknown irreversible result automatically.
Do not interpret `purge_approved` as permission to run without fresh checks.
Do not delete certificates shared by other sites. Do not delete remote
backups until their individual storage retention is independently satisfied.

## Manual Windows lab QA

1. Build Agent and API projects, run migrations 036 and 037 on a disposable DB.
2. For a deprovisioned lab site, test a clean snapshot and tampering/mismatch.
3. Test junction/reparse point rejection, path traversal, file count and size caps.
4. Verify stopped-only IIS creation after independently trusted checksum,
   and failure on site, pool or binding collision.
5. Verify the quarantine move and receipt, checksum verification and rollback.
6. Verify an interrupted move or tampered file does not trigger deletion.
7. Approve purge with a distinct administrator only after retention expiry;
   inspect four pending ledger steps and audit.
8. Cancel a preflight plan, verify no job is dispatched and no data removed.
9. Verify neither browser nor HTTP endpoint can invoke the Agent helpers.
10. Independently verify backup-set artifact checksum, database/SSL/backup
    resource ownership and cleanup policies before adding real executor paths.

**No live IIS deployment or integration-test success is asserted here.**

## Verification lease implementation (migration 038)

Migration `038_retention_verification_lease.sql` creates
`website_retention_verifications`. A tenant-authenticated reactivation
request inserts a queued verification ONLY when a ready, unexpired backup set
contains complete files-item metadata. The action still does not recreate IIS.

The API exposes mTLS-only, disposable-VM-gated routes:
`POST /agent/v1/retention-verifications/claim` and
`POST /agent/v1/retention-verifications/{verificationId}/complete`.
The claim binds backup/site/server identity, all artifact IDs, digests and
storage references, and a 2-minute token expiry. Completion requires the
same live lease, active request and server identity. Expired lease completion
is rejected, not retried blindly. Verified evidence is persisted but does
**not** authorize an IIS cutover. Failed verification is `needsAttention`.

Opt-in Agent polling requires
`ESC_AGENT_LAB_RETENTION_VERIFY=DISPOSABLE_VM_ONLY` and the existing
`ESC_AGENT_LAB_BACKUP=DISPOSABLE_VM_ONLY`,
`ESC_AGENT_LAB_REACTIVATE=DISPOSABLE_VM_ONLY` lab gates.
Control plane must independently set
`ESC_PANEL_LAB_RETENTION_VERIFY=DISPOSABLE_VM_ONLY`.

`RetentionBackupArtifactVerification` downloads/materializes the
backup-set manifest and each backup artifact to a dedicated,
pre-created proof-cache parent, checks full-file size/SHA-256,
and validates ZIP members against the embedded file SHA-256 manifest.
It does not restore application data, contact IIS, drop SQL databases,
or delete backups. Proof cache contents intentionally remain for
manual inspection; implement safe cleanup after audit evidence is
persisted and validated, before production.

**Open blockers:** per-file retained-snapshot comparison and independently
trusted approval binding; lease refresh for large artifacts; robust recovery
of expired/abandoned verification claims; full lease/run cancellation;
cross-service quiescence including SSL, deployments and migration; signed
attestation/non-replay; domain/binding ownership; Windows Server smoke tests.
Do not expose a reactivation cutover command until these are solved.

## Build and Windows test evidence

On 2026-12-09 GitHub Actions runs for
`development/v0.3-windows-hosting` on `windows-2022` and
`windows-2025` reported failure **before any job steps were recorded**.
For example run
`48342227783` returned failed jobs with empty `steps` arrays
and empty runner name; job log download returned `BlobNotFound`.
This does not establish that compiler/test assertions failed; it also
does not establish a successful build. The current execution environment
has Linux but no `dotnet` tool and no access to a connected Windows
Server. Windows IIS integration tests were **not executed**.

Before considering release, an operator with Actions access must inspect
runner provisioning/billing/organization policy, rerun the workflow,
read step logs, execute `tests/Run-All.ps1` on disposable Windows VMs,
and capture the results. Do not enable customer-hosting production gates.

## 2026-12-10 implementation update

The proof contract now includes subscription, storage layout and Document Root.
Agent checks the verified ZIP manifest against actual retained-file hashes, then
recaptures the retained tree to detect changes during a long download. Case
collisions, extra/missing files, size/content mismatches and unsafe paths fail.
Proof ZIP expansion is bounded to 20 GiB. Renewal and completion also check
other service queues and live backup retention; migration clones are excluded.

Core comparison tests and MariaDB lease/conflict/replay tests run cross-platform.
These do not execute IIS. Reactivation cutover, physical purge and Windows
crash/recovery acceptance remain unavailable until tested and accepted on lab
hosts. Earlier blocker lists describe the state before this update.
