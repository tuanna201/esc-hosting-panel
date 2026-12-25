# v0.3 Site Services — lab deployment and QA

Status: disposable Windows QA only. None of these gates authorize production use.

## File Manager

Enable on the Agent only when testing a disposable site:

```text
ESC_AGENT_LAB_FILE_MANAGER=DISPOSABLE_VM_ONLY
ESC_IIS_LAB_CONFIRM=DISPOSABLE_VM_ONLY
ESC_IIS_LAB_PRIVATE_ROOT=C:\...\dedicated-test-root
```

The File Manager is queue-based. Paths are relative to the current website
Document Root. The Agent rejects absolute paths, `..`, alternate data stream
syntax, junctions/symlinks/reparse points and recursive directory deletion.
Read/write payloads are limited to 1 MiB and one leased file operation per
website is permitted at a time.

QA should verify list/read/write/mkdir/rename/delete, UTF-8 content, empty
directory deletion, concurrent claims, path traversal and reparse-point denial.

## Redirects and Custom Error Pages

The Agent uses the normal website-operation worker:

```text
ESC_AGENT_LAB_EXECUTE_WEBSITE_OPS=DISPOSABLE_VM_ONLY
ESC_IIS_LAB_CONFIRM=DISPOSABLE_VM_ONLY
```

Redirect rules require IIS URL Rewrite. Supported redirect status codes are
301, 302 and 307. The Agent removes/replaces only redirect rules named with the
`ESC-Redirect-` prefix.

Custom Error Pages support HTTP 400–599 and must reference an existing file
inside the managed Document Root. The panel does not accept arbitrary IIS
configuration fragments.

## Key-only SFTP

SFTP is separately gated in addition to website operations:

```text
ESC_AGENT_LAB_EXECUTE_WEBSITE_OPS=DISPOSABLE_VM_ONLY
ESC_AGENT_LAB_SFTP=DISPOSABLE_VM_ONLY
ESC_AGENT_LAB_SSHD_CONFIG=C:\ProgramData\ssh\sshd_config
ESC_AGENT_LAB_SSHD_EXE=C:\Windows\System32\OpenSSH\sshd.exe
ESC_AGENT_LAB_SFTP_KEYS_ROOT=C:\ProgramData\ssh\esc-hosting-keys
ESC_IIS_LAB_PRIVATE_ROOT=C:\...\dedicated-test-root
```

Requirements:

- Windows OpenSSH Server is installed but panel code does not install it.
- The configured sshd paths/directories already exist and are administrator controlled.
- The website Document Root must be below the site root (for example `httpdocs`);
  Document Root `.` is rejected for SFTP because the chroot root must stay
  non-writable by the SFTP user.
- SFTP login names are immutable once created.
- Authentication is public-key only.
- A random Windows account password is generated locally and never returned to
  the panel or user.
- The Agent writes a managed `Match User` block, validates the full sshd
  configuration with `sshd -t`, then restarts sshd.
- The public key file is administrator/SYSTEM controlled.
- FTPS is separate from SFTP and requires its own one-time credential flow described below. Several FTPS accounts per website: see `docs/ftp-accounts.md`.

QA must test account-name collision, disable/re-enable, invalid public keys,
chroot escape attempts, sshd validation rollback, config restart failure and
access outside the website chroot.

## Scheduled Tasks

Scheduled Tasks use the website-operation worker and a separate gate:

```text
ESC_AGENT_LAB_EXECUTE_WEBSITE_OPS=DISPOSABLE_VM_ONLY
ESC_AGENT_LAB_SCHEDULED_TASKS=DISPOSABLE_VM_ONLY
ESC_IIS_LAB_PRIVATE_ROOT=C:\...\dedicated-test-root
```

The Agent creates one local Windows task identity per website. The generated
password is DPAPI LocalMachine-protected under the Agent private root and is
never returned to the panel. The account receives read/execute access to the
Document Root; tasks do not run as LocalSystem.

Supported actions:

- `httpGet`: fixed local HTTP request to the managed website with its Host header.
- `phpScript`: a relative `.php` file inside Document Root, using the
  pre-provisioned `ESC_IIS_LAB_PHP_<version>_CLI` executable.

Supported schedules:

- daily: `HH:mm`
- hourly: minute `0..59`
- interval: `5..1440` minutes

No arbitrary PowerShell, CMD, executable path or arguments are accepted from
the panel.

QA must verify Task Scheduler registration under the dedicated account,
batch-logon policy behavior, DPAPI recovery after Agent restart, file ACLs,
PHP runtime mismatch, disabled task state and stale task cleanup.

## FTPS / IIS FTP

FTPS uses a dedicated high port per website (20000–29999) and requires an
existing HTTPS certificate on the primary hostname. Plain FTP is not enabled.

API:
```text
ESC_PANEL_TRANSFER_KEY=<base64 32-byte dedicated key>
ESC_PANEL_LAB_FTP=DISPOSABLE_VM_ONLY
```

Agent:
```text
ESC_AGENT_LAB_EXECUTE_WEBSITE_OPS=DISPOSABLE_VM_ONLY
ESC_AGENT_LAB_FTP=DISPOSABLE_VM_ONLY
ESC_IIS_LAB_CONFIRM=DISPOSABLE_VM_ONLY
```

The Agent creates or updates a dedicated local Windows account, configures an
IIS FTP binding on the requested port, enables Basic Authentication, disables
anonymous authentication, requires SSL on both control and data channels, and
adds an authorization rule only for the managed user. IIS FTP user isolation
mode remains `None` because each managed website is its own FTP site/root and
has only one panel-managed FTP account.

The generated password travels only over the existing mTLS Agent channel. The
API encrypts it with the dedicated transfer key and makes it available to an
authorized user for one reveal within 15 minutes. It is never stored as
plaintext in MariaDB or audit logs. Revealing the credential consumes it.

QA must verify duplicate-port rejection on the same Windows server, TLS-required
control/data channels, rejection when HTTPS certificate is absent, one-time
credential expiry/consumption, password rotation on re-sync, account disable,
and that FTP cannot traverse above the managed site root.
