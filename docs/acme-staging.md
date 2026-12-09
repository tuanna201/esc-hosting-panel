# Automatic SSL staging workflow

Status: disposable QA/lab only. This workflow is intentionally pinned to the
Let's Encrypt ACME v2 staging directory by the Agent code. There is no setting
that switches it to production.

## Requirements

- Website creation job must be `succeeded`.
- Website must be assigned to the authenticated Windows Agent server.
- Primary HTTP binding must use port 80.
- The public DNS hostname must resolve to the staging test server and inbound
  TCP/80 must reach IIS for HTTP-01 validation.
- The managed website must be started while the HTTP-01 challenge is validated.
- API and Agent must use the existing mTLS identity controls.
- Use an isolated test site and staging certificate only.

## API configuration

Enable only on the disposable lab API:

```text
ESC_PANEL_LAB_ACME_STAGING=DISPOSABLE_VM_ONLY
ESC_PANEL_SSL_RENEWAL_SCHEDULER=1
```

The renewal scheduler creates orders only. It does not hold certificate private
keys.

## Agent configuration

Enable only on the disposable Windows IIS VM:

```text
ESC_AGENT_LAB_SERVICE=1
ESC_AGENT_LAB_ACME_STAGING=DISPOSABLE_VM_ONLY
ESC_IIS_LAB_CONFIRM=DISPOSABLE_VM_ONLY
ESC_IIS_LAB_PRIVATE_ROOT=C:\...\dedicated-test-root
ESC_ACME_STAGING_EMAIL=qa-contact@example.invalid
ESC_ACME_STAGING_ACCOUNT_KEY_FILE=C:\...\protected\acme-staging-account.dpapi
```

Use a real contact mailbox for an actual staging exercise. The account key file
contains Windows DPAPI LocalMachine-protected bytes, not plaintext PEM. Protect
the directory ACL for the Agent service identity and administrators. Back up
the staging account key only if QA requires account continuity.

## Flow

1. Customer/Admin enables Automatic SSL for a website.
2. The panel creates a queued `website_ssl_orders` row.
3. The Windows Agent for that site's server claims the order using mTLS.
4. The Agent creates/reuses a Let's Encrypt staging ACME account.
5. The Agent writes the HTTP-01 response under the verified website document
   root and confirms the response locally through IIS.
6. The staging CA validates HTTP-01 over public TCP/80.
7. The certificate private key is generated on the Windows Agent.
8. The PFX exists only in process memory long enough to import the key into
   LocalMachine/My.
9. IIS receives an HTTPS SNI binding on port 443.
10. The panel records only the certificate SHA-256 fingerprint, expiry and
    order status.
11. The HTTP-01 challenge file is removed.

## Important limitations

- Staging certificates are not trusted for production use.
- The current implementation requests the primary hostname only, not every
  Domain Alias/Subdomain.
- Wildcards are not supported because this path uses HTTP-01.
- Production ACME is deliberately unavailable.
- Certificate private keys are not stored in MariaDB or returned to the panel.
- Old renewed certificates are not automatically removed from LocalMachine/My;
  certificate garbage collection requires a separate verified workflow.
- The worker does not change Windows Firewall or DNS.
- HTTP-01 can fail when site-level IIS/request-filtering settings block
  `/.well-known/acme-challenge/`; the Agent performs a local probe first.
- QA must verify SNI binding replacement, renewal, service restart and
  certificate-store ACL behavior before any production design is approved.

## QA checks

- Reject automatic SSL for a non-port-80 website.
- Reject an Agent from another server.
- Reject disabled/revoked Agent certificates.
- Verify challenge path cannot escape the document root.
- Verify challenge reparse points are rejected.
- Verify a failed ACME order records a generic error without private material.
- Verify service restart reuses the DPAPI-protected staging account key.
- Verify renewed certificate replaces only the matching ESC SNI binding.
- Verify Start/Stop/Restart and Hosting Settings still work after HTTPS exists.
