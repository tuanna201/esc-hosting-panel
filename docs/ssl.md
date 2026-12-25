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
