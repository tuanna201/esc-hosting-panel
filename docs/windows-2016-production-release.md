# ESC Hosting Panel 1.0 production release

Use this checklist to approve a Windows Server 2016 release. Record the operator, date, source commit, artifact checksum and result for each step in the release PR.

## Release evidence

- Review the protected branch and the exact commit to release. Confirm Build/Core/Fleet results and review open Dependabot alerts with a GitHub account that can read repository security alerts.
- Verify HTTPS for `panel.esc.vn` from the approved Agent network. Confirm the expected API health response and verify the server certificate, DNS records and chain.
- Run enrollment, certificate rotation and revoked-certificate rejection with the production mTLS configuration in a test environment. Use disposable data and exercise backup and restore through the same deployment topology.
- Verify the firewall service against a dedicated IIS address. From an external test peer, observe HTTP/HTTPS connectivity before blocking, while blocked and after removal. Check IPv4, IPv6, reboot persistence and uninterrupted RDP/API/Agent access. Preserve Windows and Group Policy rules.
- Use an authorized website hostname to verify ACME issuance, IIS SNI, certificate renewal, and retention of the working binding when renewal fails.
- Build a production MSI from the reviewed commit. On the ESC signing machine, sign the approved MSI with the ESC Code Signing certificate and RFC 3161 timestamp service. Verify the signer identity and timestamp, then record the SHA-256 of the signed MSI. Keep the signing key on the signing machine.

## Deployment and rollback

1. Obtain deployment approval for the signed checksum, first target and change window. Record the approver and who can halt the rollout.
2. Before installing, back up the panel database, IIS configuration, website files and hosting databases. Record the service identities, Agent enrollment and protected configuration used by that target. Protect any recovery material containing private keys with ESC-approved access controls.
3. Verify backup integrity and restore a disposable copy before scheduling the pilot. Retain the previous signed MSI and the matching database and configuration backups.
4. Install on the approved pilot with test data. Verify API health, Agent identity, IIS/SQL reachability, firewall access and backup/restore. Expand to real data only after the approved pilot meets the release criteria.
5. If health, permissions, data integrity or access checks fail, stop the rollout and pause new work on the affected pilot. Roll back the package and configuration together. If schema changes prevent an in-place downgrade, restore the matching database backup using the agreed recovery procedure and reconcile writes made after the backup.
6. Verify the restored version, API and Agent health, site traffic, database access and audited recovery before reopening the target.
