# Architecture and development boundaries

The browser calls the central API; MariaDB stores tenant-scoped desired state,
work queues, sessions, public agent identities and audit. Windows Agents use
certificate-bound mTLS to claim work for their assigned server. A queued request
is not proof that operating-system changes succeeded.

Every authenticated write rechecks account/session/tenant authority. Agent work
and completion recheck the enabled server, pinned certificate and certificate
expiry. Rotation disables the server, clears current telemetry, records the old
pin as revoked and quarantines every active lease transactionally. A new pin is
activated explicitly. No private agent key enters the database.

Automatic placement only considers tenant assignments and subscription pinning.
Policy/health checks use current server receipt time. A locking capacity read
under the selected server lock prevents two tenants from reserving the same
last slot using stale snapshots. Existing uncertain jobs still consume capacity.

Backup restore separates artifact origin from write destination. Migration
clones reference source artifacts rather than claiming ownership of their bytes.
The coordinator waits for target provisioning, database preparation and verified
restore, then application review. Rollback stops a quiescent target and preserves
source data/DNS. It never deletes the source.

Retained reactivation proof independently checks backup artifacts and embedded
per-file checksums against the retained tree before and after the proof. Leases
renew during long reads, fail on conflicting services and cannot be revived after
expiry or replayed. Proof remains separate from IIS reactivation and purge
acceptance; no automatic physical customer purge is enabled.

Health incidents and email delivery state are durable. Acknowledgement is not
resolution. Email sending is an optional configured worker, disabled by default.
SMTP has uncertain outcomes: expired/failed sending leases require review and
are not silently retried.

The ordinary API is loopback-only. Optional two-VM agent QA binds an explicit
private IPv4 address, permits only an explicit peer, requires mTLS with online
revocation, and uses the fixed disposable DB boundary. Remote telemetry remains
the default. Remote job operations require independent disposable-VM flags on
both sides, retain every operation's existing lab gate and deny remote physical
backup cleanup. No user/admin API is exposed on that listener.

Portable CI validates builds, pure policy logic, real MariaDB transactions and
loopback HTTP/mTLS. It does not prove Windows service key ACLs, live IIS/FSRM,
NTFS tenant isolation, application migration behavior, power-loss recovery, remote
CRL availability or production upgrade safety. These are explicit acceptance
gates; Windows Server 2022/2025 tests remain deferred.
