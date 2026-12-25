# Partner API — Windows Hosting candidate

Status: local/isolated candidate. The API is tenant-scoped and shares the same
subscription/quota provisioning pipeline as the panel UI and member.esc.vn.

## Admin API keys

Admin creates Partner API clients in **Tools & Settings → Partner API**.

Each client is bound to exactly one Tenant and receives one or more scopes:

- `hosting.read`
- `hosting.write`

The generated secret is returned only once.

Key format:

```text
escp_<random 256-bit Base64URL secret>
```

MariaDB stores only:

- client UUID
- Tenant
- client display name
- non-secret key prefix
- SHA-256 of the full API key
- scopes
- enabled/revoked state
- creation/expiration/last-used timestamps

The plaintext API key is never persisted by the panel.

Admin endpoints:

```text
GET  /api/v1/admin/partner-clients?tenantId=<optional>
POST /api/v1/admin/partner-clients
PUT  /api/v1/admin/partner-clients/{clientId}/enabled
```

Example create request:

```json
{
  "tenantId": "customer-001",
  "name": "Example Partner",
  "scopes": ["hosting.read", "hosting.write"],
  "expiresUtc": null
}
```

## Authentication

Partner requests use:

```text
Authorization: Bearer escp_<secret>
```

The server hashes the presented token and matches only enabled, non-expired
clients. The authenticated Tenant comes from the API client record, never from
a request parameter.

Successful authentication updates `last_used_utc`.

Current candidate limit: 120 requests/minute on Partner routes.

## Read API

With `hosting.read`:

```text
GET /partner/v1/me
GET /partner/v1/subscriptions
GET /partner/v1/websites
```

`/me` returns the bound Tenant and scopes.

Subscription and website queries are always constrained to that Tenant.

## Create Website

Requires `hosting.write`:

```text
POST /partner/v1/websites
Idempotency-Key: <partner-generated value>
Content-Type: application/json
Authorization: Bearer escp_...
```

Example:

```json
{
  "subscriptionId": "00000000-0000-0000-0000-000000000000",
  "serverId": "win-host-01",
  "name": "customer-site",
  "hostname": "example.vn",
  "port": 80
}
```

The partner does not send a Tenant ID. The API injects the Tenant from the API
key and hashes the supplied Idempotency-Key together with the Partner client ID
to avoid collisions between clients.

Provisioning then uses the same trusted path as the normal panel:

1. validate Windows-only request;
2. verify the subscription belongs to the bound Tenant;
3. require active, in-date subscription and enabled Service Plan;
4. lock subscription quota;
5. verify aggregate Disk/Bandwidth is not already over quota;
6. enforce max website count;
7. verify Windows Server is assigned to the Tenant;
8. reserve website/domain/settings inventory;
9. queue the normal Windows Agent create job.

No Partner endpoint inserts IIS state directly.

## Common responses

Typical conflict codes include:

```text
subscription_unavailable
subscription_quota_exceeded
server_not_assigned
website_conflict
idempotency_conflict
```

Missing scope returns HTTP 403.

Invalid/revoked/expired key returns HTTP 401.

## Security boundary

The current v0.3 API remains within the existing local/isolated control-plane
boundary. Exposing Partner API to the public Internet requires the production
ingress phase: TLS termination policy, source controls/WAF, production rate
limits, secret rotation, request/audit retention and operational monitoring.

Do not expose the local lab listener as-is.

## QA checklist

- Create a key and confirm it is shown only in the create response/UI once.
- Confirm database stores SHA-256 and prefix but no plaintext API key.
- Revoke the key and confirm Partner requests immediately return 401.
- Test expiration.
- Test a read-only key against POST website: 403.
- Test a write-only key against read endpoints: 403.
- Use a subscription from another Tenant: provisioning must conflict.
- Use an unassigned Windows Server: provisioning must conflict.
- Exhaust website quota and verify Partner cannot bypass it.
- Put subscription over Disk/Bandwidth and verify new Partner allocation is
  rejected.
- Replay the same Idempotency-Key/body and verify the existing job is returned.
- Reuse the same Idempotency-Key for a different request and verify conflict.
- Have two Partner clients use the same Idempotency-Key and verify their
  derived queue keys do not collide.
- Verify Partner actor IDs and provisioning events appear in audit.
- Confirm no Partner route accepts Linux.
