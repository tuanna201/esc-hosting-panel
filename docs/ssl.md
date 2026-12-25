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
* The Agent's ACME loop itself is still the lab-gated one (`ESC_AGENT_LAB_ACME_STAGING=DISPOSABLE_VM_ONLY`); this change adds the environment switch, it does not enable issuance on the production service.
* Rate-limit awareness (production only): before sending an order to the Agent the panel counts its own recent orders for the hostname and fails the order locally (`acme-rate-limit-guard-weekly` / `-hourly`) at 4 issued certificates in 7 days or 4 failed orders in an hour (Let's Encrypt allows 5 of each). Limits shared per registered domain (50/week) or used by other ACME clients are not visible to the panel.
* Not flipped on any server by this change. Untested against the real Let's Encrypt production directory.

## Expiry notices (30/14/7/1 days)
* Worker (`SslExpiryNoticeService`, hourly, database only, ON by default; `ESC_PANEL_SSL_EXPIRY_NOTICES=0` turns it off) looks at the newest issued certificate of each active website and creates **one notice per certificate and threshold**: <=30, <=14, <=7, <=1 day left, and expired. The unique key `(site, certificate expiry, threshold)` makes repeats impossible; a certificate first seen at 5 days gets only the 7-day notice.
* Admins see the notices in the Alert Center page ("SSL certificates about to expire") and can acknowledge them. A renewal (newer issued certificate) retires the old certificate's notices. Existing server-level alerts (`ssl-expiry-record`) are unchanged.
* Customers see a warning in the website SSL tool using the same thresholds, computed from the orders they can already read.
* No email: notices are in-panel only. Migration `058_ssl_expiry_notices.sql`.
* No email: notices are in-panel only. Migration `057_ssl_expiry_notices.sql` (renumber at merge: PR 60 also uses 057).

## Wildcard certificates (design only, not implemented)
Decision: **not built in this round.** A wildcard needs the ACME DNS-01 challenge, i.e. a `_acme-challenge` TXT record on the customer's zone. DNS stays with an external provider (decided), so the panel cannot publish the record itself. The only safe flow is manual and asynchronous:

1. Customer (or admin) requests a wildcard for a domain they own on a website: `*.example.com` (+ `example.com`). The panel requires the website's primary domain to be exactly that apex. Default OFF behind `ESC_PANEL_ACME_WILDCARD=1` (panel) and `ESC_AGENT_ACME_WILDCARD=1` (Agent).
2. The Agent opens the ACME order and **only reads** the DNS-01 challenge value; it does not validate yet. It reports the TXT name and value to the panel (`awaitingDns` order state, with a TTL of for example 24 hours; no private key leaves the Agent).
3. The panel shows the customer the exact record to create (`_acme-challenge.example.com TXT <value>`), in the SSL tool, with a "Check DNS" button. The check is a read-only lookup like the Domains page check; a TXT lookup needs a small resolver library (the .NET base library only resolves A/AAAA), so it is a separate decision.
4. When the check sees the value, the panel marks the order `ready`; the Agent then asks the CA to validate, finalizes, installs the certificate through the same allow-listed install operation as other certificates, and reports completion. If the record never appears, the order expires and is marked failed with no retry loop (each failed validation counts against the Let's Encrypt limit of 5 per hour).
5. Renewal repeats the manual step every ~60 days, which is the main usability cost: this is why wildcard is only sensible for customers who will accept that, or after DNS automation exists (provider API or Windows DNS), at which point step 3 becomes automatic.

Safety rules carried over: staging by default, rate-limit guard, one active order per hostname, tenant-scoped views, no TXT value in logs, audit entries for request, DNS-ready and completion.

Open questions for the person: do customers actually need wildcards, or are per-subdomain certificates (already supported, one per hostname) enough? If DNS moves to a provider with an API, which one?
