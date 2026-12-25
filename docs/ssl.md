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
* No email: notices are in-panel only. Migration `057_ssl_expiry_notices.sql` (renumber at merge: PR 60 also uses 057).
