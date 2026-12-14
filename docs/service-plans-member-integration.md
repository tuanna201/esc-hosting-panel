# Service Plans, Subscriptions, Quotas and member.esc.vn

Status: Windows-only implementation candidate. QA must validate database
migrations 028–030 and the Windows usage collector before production use.

## Service Plan model

Admin manages Service Plans in **Hosting services → Service Plans**.

A plan currently defines:

- maximum websites per subscription;
- maximum domains per website;
- maximum databases per website;
- maximum retained backup sets per website;
- maximum Scheduled Tasks per website;
- maximum FTP/SFTP profiles per website;
- aggregate subscription Disk quota;
- aggregate monthly Bandwidth quota;
- per-database requested quota ceiling;
- maximum backup retention;
- IIS CPU limit;
- IIS private-memory recycle threshold;
- PHP entitlement;
- ASP.NET entitlement;
- Automatic SSL entitlement.

A plan cannot be disabled while an effective active subscription is using it.
Lowering quota values is allowed; existing data is not deleted. New allocations
will be rejected when the new quota is exceeded.

## Subscription model

A Subscription binds one Tenant to one Service Plan.

States:

- `active`
- `suspended`
- `cancelled`

New websites must select an effective active subscription. Legacy websites
created before migration 028 keep `subscription_id = NULL` and are
grandfathered so migration does not unexpectedly disable existing lab data.

A non-null subscription that is suspended, cancelled, expired or attached to a
disabled plan is never treated as a legacy website.

### Suspend / activate

Admin or the trusted Member integration changes subscription state in a
transaction.

Suspend/cancel:

1. refuse the transition while an IIS create job is actively leased;
2. move still-queued provisioning jobs to `needsAttention`;
3. refuse the transition if a website already has an active/needsAttention IIS
   operation;
4. update the subscription state;
5. queue a `stop` website operation for every successfully provisioned site;
6. write subscription and per-site audit events.

Activate:

1. require the plan to be enabled and the subscription time window valid;
2. refuse while a site has another active operation;
3. update the subscription state;
4. queue `start` for every successfully provisioned site.

`cancelled` is terminal for the same subscription/service identifier.

The Windows Agent may claim `stop` even after the subscription is inactive.
Start/restart/settings/rules/transfer/tasks require an effective active
subscription.

Create-job claim and successful completion also re-check subscription state, so
a suspended subscription cannot race a queued website into a successful state.

## Quota enforcement

Quota checks are transaction-bound to the subscription row.

Currently enforced when creating/updating:

- Website
- Domain
- Database and requested DB quota
- Backup and retention
- scheduled backup
- Scheduled Task
- FTP/SFTP profile
- Hosting Settings CPU/RAM
- PHP/ASP.NET entitlement
- Automatic SSL entitlement
- File Manager writes

When aggregate measured Disk or current-month Bandwidth exceeds the plan, new
quota-managed allocations are blocked. Existing customer files are never
automatically deleted.

File Manager accounts for the pending write payload before queuing it.

Hard filesystem enforcement for uploads that bypass the panel, such as direct
FTPS/SFTP/application uploads, still needs Windows FSRM or an equivalent hard
quota layer. Current usage measurement is therefore a policy/enforcement
candidate, not proof that no process can exceed disk quota between scans.

## Usage collection

Enable only in the disposable Windows lab:

```text
ESC_AGENT_LAB_USAGE=DISPOSABLE_VM_ONLY
ESC_IIS_LAB_PRIVATE_ROOT=C:\...\dedicated-test-root
```

Every five minutes the authenticated Windows Agent:

1. asks the API for at most 200 successfully provisioned websites assigned to
   its own certificate-bound server;
2. resolves each Document Root inside the managed site root;
3. rejects reparse points;
4. recursively sums file size, with a 1,000,000-file safety limit;
5. resolves that managed IIS site's numeric W3SVC log directory;
6. parses the current month's W3C logs;
7. sums `sc-bytes` and, when present, `cs-bytes`;
8. posts the batch back through mTLS.

The API verifies every site belongs to that Agent server before updating the
current usage ledger and appending a history sample.

Subscription Usage displays measurement freshness and explicit Disk/Bandwidth
over-quota state.

## member.esc.vn product mapping

Admin maps a Member Product ID to a Service Plan in the Service Plans page.

MariaDB stores:

- Product ID
- Plan ID
- enabled/disabled state
- updating admin and timestamp

No webhook secret is stored or returned by this mapping UI.

## Member webhook authentication

Configure a dedicated 32-byte Base64 key:

```text
ESC_PANEL_MEMBER_WEBHOOK_KEY=<base64 32-byte key>
# or
ESC_PANEL_MEMBER_WEBHOOK_KEY_FILE=<absolute ACL-protected path>
```

The key must differ from JWT, MFA, transfer and database credential keys.

Endpoint:

```text
POST /api/v1/integrations/member/services/sync
X-ESC-Member-Timestamp: <Unix seconds>
X-ESC-Member-Signature: <64 hex HMAC-SHA256>
Content-Type: application/json
```

Canonical signed bytes:

```text
<timestamp>\n<exact raw request body>
```

Requests outside ±5 minutes are rejected.

Example body:

```json
{
  "eventId": "evt-20261209-0001",
  "serviceId": "service-12345",
  "productId": "133200",
  "tenantId": "customer-001",
  "displayName": "ESC Hosting Subscription",
  "state": "active",
  "serverId": "win-host-01",
  "siteName": "customer-site",
  "hostname": "example.vn",
  "port": 80
}
```

Website fields may be omitted when Member should only synchronize subscription
state.

## Idempotency and provisioning

`eventId` is unique and stores SHA-256 of the exact request body.

- same event ID + same request body: return the processed subscription result;
- same event ID + different request body: conflict;
- new event ID for the same service: update the existing external subscription.

Subscriptions use:

```text
external_source = member.esc.vn
external_service_id = <Member serviceId>
```

For an active event with Server/Site/Hostname present, the API then calls the
trusted Member provisioning path. That path uses the same subscription lock,
server assignment check, idempotency, website inventory reservation and quota
checks as the normal Website UI.

The old direct `POST /tenants/{tenant}/jobs` provisioning route is disabled
to prevent bypassing Subscription quota enforcement.

If subscription synchronization succeeds but website provisioning temporarily
fails, a later Member event for the same service can retry provisioning
idempotently.

## QA checklist

- Create/update/disable Service Plans and confirm active-plan disable is blocked.
- Create two subscriptions under the same Tenant and confirm websites count
  against only their selected subscription.
- Exhaust Website, Domain, DB, Backup, Task and Transfer quotas.
- Reduce a plan below current usage; verify data remains but new allocations
  are blocked.
- Suspend a subscription and verify all succeeded sites receive Stop operations.
- Activate and verify Start operations are queued only after Stop work is clear.
- Try suspension while a provisioning job is leased; transition must conflict.
- Confirm queued create jobs become `needsAttention` on suspension.
- Confirm Agent cannot claim a new create job from an inactive subscription.
- Confirm Agent cannot report verified create success after suspension.
- Disable PHP/ASP.NET/SSL entitlements and verify new settings are rejected.
- Run usage collector with normal IIS logs and compare monthly byte totals.
- Add a reparse point inside site content; usage measurement for that site must
  fail without trusting the target.
- Exceed Disk or Bandwidth and verify new allocations are rejected.
- Send Member webhook with bad HMAC, old timestamp and malformed signature.
- Replay identical event ID/body and verify idempotent response.
- Replay same event ID with a different body and verify conflict.
- Disable a Product mapping and verify Member sync cannot resolve it.
- Send active Member event with unassigned Windows Server and verify no website
  bypass occurs.
- Send suspend/activate Member events and verify the same lifecycle/audit path.
- Confirm Member webhook key never appears in API response, UI, DB or audit.
