# SSL/TLS management

## What exists
| Capability | Status |
| --- | --- |
| Per-website automatic SSL (ACME HTTP-01 order, provider shown as staging) | Existing; customer enables/disables in the website SSL tool |
| Orders list with state, expiry and last error per website | Existing; customer view now also shows the current expiry and auto-renew state |
| Renewal scheduling (`ESC_PANEL_SSL_RENEWAL_SCHEDULER=1`) | Existing; creates renewal orders `renew_before_days` (default 30) before expiry |
| Issuing and IIS binding by the Agent | Existing, gated by the Agent's ACME/IIS lab or production flags |
| **Admin overview of all certificates** (Tools > "SSL certificates") | New, read only: expired, expiring within 7 days, in renewal window, failed, pending, none, valid; filter and search |
| **HTTPS redirect per website** | New, OFF by default (see below) |
| Customer-uploaded certificate (PFX/PEM + key) | Not built: handling customer private keys needs a separate secret design |
| Wildcard certificates (DNS-01) | Not built: DNS stays with an external provider |
| Notification when a certificate is about to expire | Not built: the overview shows it; the alert center can be wired later |

## HTTPS redirect
One reserved rule (`httpsRedirect`) in the existing web-rule pipeline; no new table or migration.

* Panel: `ESC_PANEL_HTTPS_REDIRECT=1` must be set to **enable** a redirect. Disabling is always allowed. Enabling also requires an issued, unexpired certificate for that website, so visitors are never sent to a broken HTTPS site.
* Agent: `ESC_AGENT_HTTPS_REDIRECT=1` must be set. If a rule set contains the redirect while the flag is off, the website operation fails visibly instead of silently skipping it.
* IIS: one URL Rewrite rule named `ESC-HttpsRedirect` placed first in the site's rewrite rules: plain HTTP gets a 301 to the same host and path over HTTPS. `/.well-known/acme-challenge/` is excluded so renewal still works. The rule is removed when the redirect is disabled.
* Only one website change can be pending per site, so a second toggle while the first is queued returns "try again later".

## Tested and not tested
Tested: classification rules (Core), admin-only overview query, redirect precondition (no/expired certificate refused), tenant isolation, one pending change per site (MariaDB integration), frontend template and helpers.
Not tested: the IIS rewrite rule on a real Windows Server (the code compiles for the Windows target; try it on the disposable lab first), the overview with real ACME data.

## ACME environment (staging by default)
* Default is Let's Encrypt **staging**: certificates are not trusted by browsers. Nothing changes unless both sides opt in.
* Panel: `ESC_PANEL_ACME_DIRECTORY=production` (invalid values stop the API at startup). The value is sent with each claimed order and shown on the admin SSL page.
* Agent: `ESC_AGENT_ACME_PRODUCTION=1` **and** an account key file whose name ends in `.production.dpapi` (a staging account key cannot be reused in production). Otherwise the Agent fails the order with `acme-production-not-allowed` before contacting Let's Encrypt.
* The ACME loop is gated. Labs use `ESC_AGENT_LAB_ACME_STAGING=DISPOSABLE_VM_ONLY` (Agent) and `ESC_PANEL_LAB_ACME_STAGING=DISPOSABLE_VM_ONLY` (panel). A production service refuses every `*_LAB_*` variable at startup, so production has its own switches: **Agent** `ESC_AGENT_ACME_ISSUANCE=1`, `ESC_AGENT_ACME_EMAIL`, `ESC_AGENT_ACME_ACCOUNT_KEY_FILE` (ends in `.production.dpapi`, in a directory only SYSTEM/Administrators can read; the Agent creates the DPAPI-protected key on the first order) and, for real certificates, `ESC_AGENT_ACME_PRODUCTION=1`; **panel** `ESC_PANEL_ACME_ISSUANCE=1` (only counts with `ESC_PANEL_PRODUCTION_AGENT_EXECUTION=1`). All default off. Change env with the Agent stopped first, then the API. Revert by removing the variables.
* Rate-limit awareness (production only): before sending an order to the Agent the panel counts its own recent orders for the hostname and fails the order locally (`acme-rate-limit-guard-weekly` / `-hourly`) at 4 issued certificates in 7 days or 4 failed orders in an hour (Let's Encrypt allows 5 of each). Limits shared per registered domain (50/week) or used by other ACME clients are not visible to the panel.
* Not flipped on any server by this change. Untested against the real Let's Encrypt production directory.

## Expiry notices (30/14/7/1 days)
* Worker (`SslExpiryNoticeService`, hourly, database only, ON by default; `ESC_PANEL_SSL_EXPIRY_NOTICES=0` turns it off) looks at the newest issued certificate of each active website and creates **one notice per certificate and threshold**: <=30, <=14, <=7, <=1 day left, and expired. The unique key `(site, certificate expiry, threshold)` makes repeats impossible; a certificate first seen at 5 days gets only the 7-day notice.
* Admins see the notices in the Alert Center page ("SSL certificates about to expire") and can acknowledge them. A renewal (newer issued certificate) retires the old certificate's notices. Existing server-level alerts (`ssl-expiry-record`) are unchanged.
* Customers see a warning in the website SSL tool using the same thresholds, computed from the orders they can already read.
* No email: notices are in-panel only. Migration `058_ssl_expiry_notices.sql`.

## Customer certificate upload (default OFF)

A customer can install a certificate they bought elsewhere (PFX, or PEM certificate + unencrypted key + optional CA bundle).

**Switches.** Panel: `ESC_PANEL_SSL_UPLOAD=1` and `ESC_PANEL_SSL_UPLOAD_KEY` (base64 of 32 random bytes, different from every other key). Without both the API answers 501 and the panel starts normally; with the flag but a bad key the panel refuses to start. Agent: `ESC_AGENT_SSL_UPLOAD=1` on an execution-enabled Agent (production or lab). Both sides are needed; a mismatch just leaves the order queued until it expires.

**Validation (in the API, before anything is stored).** Size limits (PFX 64 KB, each PEM field 32 KB, password 256 chars, request body 256 KB); the private key must match the certificate (sign/verify probe); the leaf must be a server certificate (not a CA, `serverAuth` or no EKU); RSA at least 2048 bits or ECDSA at least 256 bits, no MD5/SHA-1 signatures; not before/after dates (at least one day must remain); the website's primary hostname must be in the SAN list (one `*.` label wildcard allowed, CN ignored when SAN exists); the chain must build to a trusted root using the intermediates supplied (revocation is not checked: the panel makes no outbound calls). Errors are short codes (`key-mismatch`, `domain-mismatch`, `chain-untrusted`, ...) and never echo the upload.

**Handling of the key.** The validated bundle is re-exported as a PFX with a new random password, so the customer's file and password are dropped immediately. That PFX and its password are sealed with AES-256-GCM (order id as associated data) into `ssl_upload_secrets`, kept at most one hour, and deleted when the Agent claims the order, when the request is cancelled, or when it expires. The body is never logged; audit records hold only the site id, order id and error code. The Agent decrypts nothing from disk: it receives the PFX over its pinned mTLS channel, installs it via the same SNI-binding action as ACME (store add, binding switch, verify, rollback on failure), and zeroes the bytes.

**Flow.** `POST /api/v1/tenants/{t}/websites/{s}/ssl-upload` queues an order with provider `upload` (409 if automatic SSL is on, another order is active, or the hostname changed). The Agent claims it at `/agent/v1/ssl-uploads/claim` and reports through the existing `ssl-orders/{id}/complete|fail` endpoints, so the order list, expiry overview and notices treat it like any certificate. `DELETE` cancels a pending request. ACME claims ignore `upload` orders and automatic SSL cannot be switched on while one is pending.

**Not tested here.** No real PFX has been installed into IIS; the Agent path compiles and the Windows store/binding code is the same as for ACME, which is also lab-only. Test on a disposable Windows lab with `ESC_AGENT_SSL_UPLOAD=1` before enabling anywhere real. Uploaded certificates are not renewed automatically: expiry notices (30/14/7/1 days) are the reminder.

## Wildcard certificates (design only, not implemented)
Decision: **not built in this round.** A wildcard needs the ACME DNS-01 challenge, i.e. a `_acme-challenge` TXT record on the customer's zone. DNS stays with an external provider (decided), so the panel cannot publish the record itself. The only safe flow is manual and asynchronous:

1. Customer (or admin) requests a wildcard for a domain they own on a website: `*.example.com` (+ `example.com`). The panel requires the website's primary domain to be exactly that apex. Default OFF behind `ESC_PANEL_ACME_WILDCARD=1` (panel) and `ESC_AGENT_ACME_WILDCARD=1` (Agent).
2. The Agent opens the ACME order and **only reads** the DNS-01 challenge value; it does not validate yet. It reports the TXT name and value to the panel (`awaitingDns` order state, with a TTL of for example 24 hours; no private key leaves the Agent).
3. The panel shows the customer the exact record to create (`_acme-challenge.example.com TXT <value>`), in the SSL tool, with a "Check DNS" button. The check is a read-only lookup like the Domains page check; a TXT lookup needs a small resolver library (the .NET base library only resolves A/AAAA), so it is a separate decision.
4. When the check sees the value, the panel marks the order `ready`; the Agent then asks the CA to validate, finalizes, installs the certificate through the same allow-listed install operation as other certificates, and reports completion. If the record never appears, the order expires and is marked failed with no retry loop (each failed validation counts against the Let's Encrypt limit of 5 per hour).
5. Renewal repeats the manual step every ~60 days, which is the main usability cost: this is why wildcard is only sensible for customers who will accept that, or after DNS automation exists (provider API or Windows DNS), at which point step 3 becomes automatic.

Safety rules carried over: staging by default, rate-limit guard, one active order per hostname, tenant-scoped views, no TXT value in logs, audit entries for request, DNS-ready and completion.

Open questions for the person: do customers actually need wildcards, or are per-subdomain certificates (already supported, one per hostname) enough? If DNS moves to a provider with an API, which one?
