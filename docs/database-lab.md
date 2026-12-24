# Database provisioning — disposable Windows QA

Status: lab candidate only. Database provisioning remains disabled unless every
relevant gate is explicitly enabled on the disposable Windows VM.

## Panel

Required for database creation:

```text
ESC_PANEL_DATABASE_CREDENTIAL_KEY=<base64 32-byte dedicated key>
ESC_PANEL_LAB_DATABASES=DISPOSABLE_VM_ONLY
```

The database credential key must be different from the JWT, MFA and transfer
credential keys. Database passwords are encrypted with AES-GCM and can be
revealed once for 15 minutes after successful provisioning.

Admin registers the engines actually installed on each Windows Server from the
**DB Engines** control. Supported engine identifiers are:

- `sqlserver`
- `mysql`
- `mariadb`

Customers can request only engines enabled on the Windows Server assigned to
their website.

## Agent

Common gate:

```text
ESC_AGENT_LAB_DATABASES=DISPOSABLE_VM_ONLY
```

SQL Server:

```text
ESC_SQL_LAB_CONFIRM=DISPOSABLE_VM_ONLY
ESC_SQL_LAB_CONNECTION=<local SQL Server administrator connection>
```

MySQL/MariaDB:

```text
ESC_MYSQL_LAB_CONFIRM=DISPOSABLE_VM_ONLY
ESC_MYSQL_LAB_CONNECTION=<local MySQL/MariaDB administrator connection>
```

Both provisioners reject non-local database servers. Passwords are generated
on the Agent. The password is uploaded to the panel over the authenticated mTLS
Agent channel only after the database, login/user and permissions are verified.

If provisioning may have changed the database server but verification does not
complete, the operation becomes `needsAttention`. The Agent deliberately does
not DROP the database or login automatically because ownership/state can no
longer be proven safely.

## Naming

The panel does not accept customer-supplied database or login names. They are
derived from the immutable database UUID:

```text
Database: escd_<32 hex chars>
Login:    escu_<32 hex chars>
```

This same derivation is independently checked by the Agent before executing
database commands.

## Permissions

SQL Server creates a database login/user with `db_datareader` and
`db_datawriter`; it does not grant `db_owner`.

MySQL/MariaDB grants privileges only on the generated database to the generated
local-host user.

The requested quota is currently desired-policy metadata for monitoring and
package enforcement. It is not yet a hard database-size limit for every engine.

## QA checks

- Agent certificate belonging to another Windows Server cannot claim the job.
- Disabled DB engine cannot be requested or claimed.
- Duplicate generated database/login names are rejected at preflight.
- Password reveal succeeds once, expires after 15 minutes, and cannot be
  retrieved from audit logs.
- Missing database credential key prevents new database requests.
- SQL Server and MySQL/MariaDB administrator connection strings reject remote
  hosts.
- Partial provisioning moves to `needsAttention` and is never automatically
  dropped/replayed.
- Confirm SQL Server user is not db_owner.
- Confirm MySQL/MariaDB user cannot access another customer's database.
- Confirm Agent/service restart does not replay a leased/needsAttention job.
