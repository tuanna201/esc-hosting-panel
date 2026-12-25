# ESC Hosting Panel 1.0 production release

Use this checklist to approve a Windows Server 2016 release. Record the operator, date, source commit, artifact checksum and result for each step in the release PR.

## Release evidence

Current gate (15 December 2026): the public IIS site is the sign-in pilot, not the
full management panel. The production Agent transport branch is telemetry-only.
Its IIS, SQL Server, backup and restore executors still require disposable-VM
settings internally, so those jobs must not be claimed in production. Do not
enable `ESC_PANEL_PRODUCTION_ADMIN` or route real customer work to this branch
until the executors and matching API endpoints have been ported and the complete
Windows Server 2016 pilot passes. On 15 December 2026, ESC installed the
dedicated standalone Agent CA on `WIN-DQCOBRLHMSQ`. Its CRL and issuing
certificate are served only to loopback clients on TCP 18577. A disposable
client certificate passed online CDP validation, then was revoked and rejected
after CRL publication; its private key and temporary request material were
removed. Enroll a separate production Agent certificate only as part of the
reviewed production service deployment.

- Review the protected branch and the exact commit to release. Confirm Build/Core/Fleet results and review open Dependabot alerts with a GitHub account that can read repository security alerts.
- Verify HTTPS for `panel.esc.vn` from the approved Agent network. Confirm the expected API health response and verify the server certificate, DNS records and chain.
- Run enrollment, certificate rotation and revoked-certificate rejection with the production mTLS configuration in a test environment. Use disposable data and exercise backup and restore through the same deployment topology.
- Verify the firewall service against a dedicated IIS address. From an external test peer, observe HTTP/HTTPS connectivity before blocking, while blocked and after removal. Check IPv4, IPv6, reboot persistence and uninterrupted RDP/API/Agent access. Preserve Windows and Group Policy rules.
- Use an authorized website hostname to verify ACME issuance, IIS SNI, certificate renewal, and retention of the working binding when renewal fails.
- Record the SHA-256 of the reviewed deployment bundle and verify it on the target before installation. MSI packaging and code signing are deferred from this release scope.

## Public API handoff

On the Windows Server 2016 VM, the IIS site for `panel.esc.vn` runs `Api.exe` in process through the ASP.NET Core Module. The separate `ESCPanelApiLab` service listens on loopback port 5000. The IIS health request returned HTTP 403 and the loopback service health request returned HTTP 200. The in-process site and the loopback service must be verified separately.

Before changing the public site, record the approved production API artifact and upstream listener, the IIS site and TLS bindings, the panel database and the Agent mTLS endpoint. Record the IIS configuration and the deployed files required to restore the original site. A production pilot requires a production upstream listening on the intended private interface and serving the expected health response from IIS.

Verify the public HTTPS path against the approved upstream with disposable data. Confirm valid requests reach the application and unauthenticated requests cannot read tenant or administrative data. Confirm Agent endpoints and development endpoints are unavailable over the public site. A proxy runs on the same host as the loopback listener, so loopback checks alone cannot enforce which routes are public.

To opt in to public liveness on the reviewed API build, set `ESC_PANEL_PUBLIC_HEALTH_HOST=panel.esc.vn` in its deployment configuration. This admits only `GET /api/v1/health` for that HTTPS hostname on the standard port and returns only `{"status":"ok"}`. It checks the process is reachable. Validate database access and Agent mTLS separately before approving the release. The setting is disabled by default.

Keep the Agent mTLS endpoint on its own restricted transport. Confirm certificate revocation, server assignment and lease completion on that transport. Verify backup and restore through the production test configuration before approving a real data pilot.

## Same-host production target

ESC selected `WIN-DQCOBRLHMSQ` for the production API and IIS site. Use a separate production service identity, deployment directory, listener and panel database on the selected server. The program serving public panel routes needs the production authentication configuration. Bind the production API upstream to loopback and cut IIS over to that upstream only after the verified deployment bundle and isolated pilot have passed. Keep TCP 5000 assigned to the QA service during testing.

A separate local listener or a restricted private interface must terminate the production Agent mTLS connection. Remove exposure of Agent endpoints on the public IIS site by design. Verify invalid and revoked Agent certificates are rejected, tenant and server identities remain bound to their jobs, and the public IIS request cannot reach Agent operations.

Windows Server 2016 extended support ends January 12, 2027. Confirm how ESC will receive OS security updates on this host after that date as part of release approval. [Microsoft lifecycle](https://learn.microsoft.com/lifecycle/products/windows-server-2016)

## Production sign-in pilot

The sign-in pilot reuses the Panel login form at the site root. Set `ESC_PANEL_SIGNIN_HTTPS_HOST` to the exact approved HTTPS hostname. The pilot admits the login UI and account session routes. Administration, provisioning, Agent, development and MFA enrolment routes remain private. The public process refuses lab modes.

Provision a separate Panel database, a least-privilege application account and protected credential files for `ESC_PANEL_DATABASE_FILE`, `ESC_PANEL_JWT_KEY_FILE` and `ESC_PANEL_MFA_KEY_FILE`. Set `ESC_PANEL_SIGNIN_DATABASE` to the exact application schema name. Apply migrations under an authorised deployment identity, then run the public process under its application account. Enrol the operator in MFA through the private admin setup before enabling the sign-in pilot. Recovery codes are single-use.

On the selected Windows Server 2016 host, use `installer/Initialize-PanelSignInDatabase.ps1` with a protected administrator connection file for the local MariaDB service. Supply a new credentials output directory under an administrator-controlled parent. The tool creates `esc_panel_prod`, applies the repository migrations and grants a loopback-only application account data access to that schema. It writes `panel.db`, `jwt.key` and `mfa.key` in an Administrators/SYSTEM-only directory. Give the selected production IIS application pool read access to those three files during deployment. Remove any temporary DBA connection file through ESC's credential-handling process after provisioning.

If bootstrap stops after creating the database, inspect the new schema and migration log before attempting recovery. The tool refuses to reuse an existing schema or application account.

The initial administrator is enrolled from an interactive console on the VM using `installer/Panel.AdminBootstrap`. Supply the protected credentials directory and the approved username. Enter the password directly in the console and complete a live authenticator challenge before the account and MFA enrolment are committed. Save the single-use recovery codes in the approved access vault. The program refuses redirected streams and a schema that already has an administrator.

Verify sign-in with an enrolled operator, rejection of accounts without MFA, session revocation, and denial of administrative and Agent routes over the public IIS binding. Keep the live health-only release available for rollback until the pilot passes.

## Production Agent execution configuration

The production Agent must run as `ESCPanelAgentProduction` with both
`ESC_AGENT_PRODUCTION_SERVICE=1` and `ESC_AGENT_PRODUCTION_EXECUTION=1` set in
its service environment. Execution is disabled if the second setting is absent.
Use dedicated, Administrator/SYSTEM-protected values for
`ESC_AGENT_PRODUCTION_PRIVATE_ROOT`, `ESC_AGENT_PRODUCTION_BACKUP_ROOT`,
`ESC_AGENT_PRODUCTION_SQL_CONNECTION` and
`ESC_AGENT_PRODUCTION_MYSQL_CONNECTION`. Database connections must remain
loopback-only. When MySQL or MariaDB backup is enabled, configure the production
dump and client executable paths separately from all lab settings.

Do not enable the execution setting until the production API listener is
configured with `ESC_PANEL_PRODUCTION_AGENT_MTLS=1` and its corresponding
production operation endpoints have passed a disposable site acceptance test.

## Deployment and rollback

1. Obtain deployment approval for the reviewed source commit, bundle checksum, first target and change window. Record the approver and who can halt the rollout.
2. Before installing, back up the panel database, IIS configuration, website files and hosting databases. Record the service identities, Agent enrollment and protected configuration used by that target. Protect any recovery material containing private keys with ESC-approved access controls.
3. Verify backup integrity and restore a disposable copy before scheduling the pilot. Retain the previous deployment bundle and the matching database and configuration backups.
4. Install on the approved pilot with test data. Verify API health, Agent identity, IIS/SQL reachability, firewall access and backup/restore. Expand to real data only after the approved pilot meets the release criteria.
5. If health, permissions, data integrity or access checks fail, stop the rollout and pause new work on the affected pilot. Roll back the package and configuration together. If schema changes prevent an in-place downgrade, restore the matching database backup using the agreed recovery procedure and reconcile writes made after the backup.
6. Verify the restored version, API and Agent health, site traffic, database access and audited recovery before reopening the target.

### Existing administrator with no enrollment

From a private elevated console on the Windows host run the new Panel.AdminBootstrap
with `--enroll-existing <protected-folder> <username>`. Enter the current password,
enroll the displayed key locally and confirm with one fresh code. This mode requires
an active administrator without TOTP or recovery records. It revokes existing
sessions on successful registration and leaves the password unchanged. Store the
single-use recovery codes privately, close the console and wait for a fresh code.

On HTTPS a verified TOTP login can opt into remembering that browser for ten
minutes. Password verification is always required. This proof is bound to the
account, enrollment and accepted counter and kept in the IIS worker's memory
using a digest of a secure HttpOnly cookie. New OTP logins, explicit forget and
worker restarts revoke it. Regular logout ends the session but retains browser
trust until expiry. Use the forget-and-sign-out button on the account page
to revoke early. Expiry affects new logins, not existing sessions.

## Read-only admin acceptance on isolated IIS

Use Python 3.10+ from a trusted workstation with the test CA installed. Verify
the target DNS name before entering short-lived test JWTs at the hidden prompts
(Admin then Customer, without the Bearer prefix). Use a small test dataset
(responses under 4 MiB). Do not paste tokens in logs or command arguments.

Run `python scripts/check_panel.py panel.example.test pilot` with the admin
flag off. On an isolated acceptance instance configured for admin testing only,
run the same command with `admin` instead of `pilot`. Repeat pilot after rollback.
The check expects both sessions to identify their roles and mode, and requires
HTTP 403 for anonymous and Customer access to server, account and host/service
metrics lists. Only Admin in admin mode should receive JSON on those routes.
All checked responses must forbid storage. Redirects are failures.
Record mode and result. This does not approve writes, tenant isolation, Agent
execution or enabling admin access on the public pilot.
