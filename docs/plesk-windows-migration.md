# Plesk Windows → ESC Hosting Panel: migration development gate

Scope approved: website, web files, SQL Server databases, SSL. Email and DNS are excluded.
This is a staged import design and read-only export inspection, not a working
Plesk-to-ESC migration or permission to switch production traffic.

## Source capture and inspection

On the Plesk Windows source, an administrator exports only the intended
subscription with the official [Plesk Windows backup CLI](https://docs.plesk.com/en/for-hosters-and-providers/cli-windows/using-command-line-utilities/pleskbackup-backing-up-content-and-configuration/)
using `--domains-name` and `--output-file` options. Keep the source running and retain a copy of the
original export. Do not put source credentials or private keys in a repository.
Plesk's [export ZIP structure](https://docs.plesk.com/en/for-hosters-and-providers/advanced-admin-windows/backing-up-restoring-and-migrating-data/restoring-data/defining-objects-for-restoration/backup-file-structure/) has its own XML metadata and nested content archives; it is
not an ESC backup and must never be fed to ESC's Restore API directly.

Run `dotnet run --project tools/PleskPreflight -- <export.zip>` offline on an
isolated machine. The command only inspects the ZIP central directory and XML;
it emits SHA-256, entry count, declared expanded size and metadata paths. It
rejects traversal, duplicate/case-colliding names, symlinks, DTDs, oversized
metadata and files outside configured inspection bounds. It does not extract
content, validate Plesk's schema, or claim that a backup is restorable. The
archive hash is the starting evidence for later transfer verification.

For an export whose website ZIP and SQL Server BAK are direct ZIP entries,
an operator may stage those two explicitly selected entries offline:

```text
dotnet run --project tools/PleskPreflight -- stage export.zip EXPORT_SHA256 exact/path/site.zip exact/path/database.bak new-stage-directory
```

The output contains `website.zip`, `database.bak` and a JSON receipt on stdout
with the two SHA-256 hashes. The destination must not already exist; a failed
copy leaves its partial directory for investigation. The website ZIP is checked
for traversal, case-insensitive duplicates and unsafe link entries. This
manual handoff does not validate Plesk object ownership, select a document root,
parse IIS settings, verify a SQL Server backup, provision a target, import SSL,
or publish artifacts into ESC storage. Plesk versions may package SQL backups
inside other archives, so a missing direct BAK entry must stop this operation.

## Required importer behavior before a migration can be queued

1. Bind exactly one selected Plesk subscription/domain and its source export
   hash to a target ESC subscription and a *staging* hostname. Record the
   source platform/version, item inventory and operator; reject unsupported
   content instead of silently dropping it.
2. Parse Plesk metadata and nested content archives under bounded expansion,
   verify item checksums after transfer, and map the web root and application
   settings to the target. Reject absolute paths, reparse points, collisions,
   reserved names and unexpected IIS bindings before writing any files.
3. Map each SQL Server database and its application connection settings.
   Stage new databases and credentials on the target; prove database reads and
   writes with a disposable application. Preserve the source databases.
4. Record SSL certificate metadata and domain ownership. Import a certificate
   only with a securely transferred, verified private key and explicit
   administrator action, or issue a new staging certificate when domain
   validation is possible. Never copy a Plesk fingerprint alone as proof that
   the ESC IIS HTTPS binding works.
5. Verify HTTP/HTTPS application behavior on the staging hostname, file counts
   and hashes, database contents and connections, then record an administrator
   attestation. On failure, stop the target and preserve source and evidence.
   Production DNS change, email and DNS migration are outside this workflow.

Current ESC migration expects an ESC-native backup with embedded manifest and
SHA-256 checks; no Plesk adapter, item mapping or end-to-end Windows lab run is
implemented yet. Do not mark this gate accepted on the basis of a ZIP preflight.
