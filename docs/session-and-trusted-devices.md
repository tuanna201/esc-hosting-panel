# Session lifetime and "remember this device"

## How a session works

- Sign-in creates a row in `panel_sessions` and a signed JWT (`jti` = session id). The JWT lives for the
  **hard cap** (`ESC_PANEL_SESSION_MAX_HOURS`); the row's `expires_utc` is the **sliding idle window**
  (`ESC_PANEL_SESSION_IDLE_MINUTES`). API access needs both to be valid, so revoking or expiring the row ends access at once.
- `POST /api/v1/auth/session/extend` slides `expires_utc` to now + idle, never past created + hard cap and never shorter.
  The token is not replaced.
- The web app extends automatically while the user is active (once half of the idle window is used), shows a countdown
  banner with **Stay signed in** two minutes before the end, and signs out with a visible "session expired" message
  at expiry or on any 401. Production returns 401 (not 403) for a dead session on admin/tenant routes.

## Page reload (phones, pull-to-refresh)

- The access token of a normal sign-in is kept in `sessionStorage` (this tab only, gone when the tab is closed; never
  `localStorage`). On load the app asks the server (`session/extend`, then `auth/me`) and only then shows the user as
  signed in, so idle timeout, hard maximum, revocation and disabled accounts still apply. A rejected token is deleted and
  the sign-in form shows the "session expired" message; a network failure keeps it for the next reload.
- Login-as (impersonation) tokens are never stored: a reload returns to the administrator session, and the impersonation
  session ends by itself at its own limit.
- Sign-out and any 401 delete the stored token. Closing the tab ends the browser-side session; a remembered device is
  still what keeps users signed in across tabs and browser restarts.
- No server or environment change is needed. Regression tests: `tests/session-store.test.js` and, in a browser (desktop,
  Android and iPhone profiles), `node tests/session-reload.cjs` after `npm run build`.

## Remember this device

- At sign-in (password + authenticator code, not a recovery code) the user can tick **Remember this device**.
- The server stores a random 256-bit secret as SHA-256 only (`panel_trusted_devices`); the browser keeps
  `<device id>.<secret>` in the `__Host-esc-device` cookie (`HttpOnly; Secure; SameSite=Strict; Path=/`).
- `POST /api/v1/auth/device/resume` (same-origin only, cookie only) opens a new session without password or code.
  It fails when the device is revoked or expired, the account is disabled, or MFA is no longer enabled.
- **MFA interaction:** the device window starts at the last full password + MFA sign-in. When it ends the device stops
  working and the user signs in with password + MFA again (default 14 days, admins 7 days).
- Revocation: Account page lists devices with Revoke; revoking also revokes the sessions opened through the device.
  Explicit sign-out forgets the current device. Password reset, role change, tenant change, MFA enrolment and account
  disable revoke all devices of the account. A browser's new remembered login replaces its previous device, and an
  account keeps at most 10 devices (oldest dropped).
- Every remember/resume/revoke/forget is written to the audit log (`auth.device.*`).

## Configuration (environment variables, all optional)

| Variable | Default | Range | Meaning |
|---|---|---|---|
| `ESC_PANEL_SESSION_IDLE_MINUTES` | 30 | 5-120 | Idle window; extended while the user is active |
| `ESC_PANEL_SESSION_MAX_HOURS` | 12 | 1-24 | Hard cap from sign-in; must be >= idle window |
| `ESC_PANEL_DEVICE_TRUST_DAYS` | 14 | 0-30 | Remembered-device window / MFA re-check period. 0 disables the feature |
| `ESC_PANEL_DEVICE_TRUST_ADMIN_DAYS` | 7 (or the value above if lower) | 0-30 | Same for Admin accounts. 0 = admins cannot remember a device; must be <= user value |

Invalid values stop the API at startup. The feature needs the HTTPS production sign-in host
(`ESC_PANEL_SIGNIN_HTTPS_HOST`) because the cookie is `Secure`; lab HTTP mode keeps the old behaviour
(sessions still get the sliding idle window and the expiry UI).

## Upgrade

Apply migration `048_trusted_devices.sql` (new table `panel_trusted_devices`, nullable `panel_sessions.device_id`) before
deploying the new API. Existing sessions keep working until their own expiry. The previous in-memory 10-minute
"remember MFA" proof (`BrowserMfa`, `X-ESC-Forget-Browser`) is replaced by this feature.
