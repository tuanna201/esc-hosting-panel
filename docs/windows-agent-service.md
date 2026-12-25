# Windows Agent lab service deployment

The current Agent supports Windows Service hosting as ESCPanelAgentLab. This
procedure is for a disposable Windows VM only; it does not enable remote
transport or production IIS provisioning.

## Preparation

- Publish the Agent project for the target Windows Server architecture.
- Put the published binaries in a dedicated administrator-controlled directory.
- Use a dedicated service identity, with only the permissions needed for the lab.
- Restrict write access to the executable directory, CA file, client certificate
  and configuration to the designated administrators and service identity.
- Prefer a machine certificate store with a private-key ACL for future production
  enrollment. The existing lab client loads a PFX with UserKeySet; confirm that
  the chosen service identity can load it with its actual Windows profile.
- Register the public certificate in the panel and activate the matching server
  record before starting the agent.

## Service installation

From an elevated PowerShell session on the disposable VM, use the following
example with the actual absolute published executable path and a separately
provisioned service account. Do not put passwords or private-key material in
the command line or repository.

```powershell
$exe = 'C:\ESC\Agent\Agent.exe'
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Agent executable not found' }
if (Get-Service -Name ESCPanelAgentLab -ErrorAction SilentlyContinue) { throw 'Service already exists' }
$credential = Get-Credential -Message 'Dedicated lab service account'
New-Service -Name ESCPanelAgentLab -BinaryPathName ('"' + $exe + '"') -Credential $credential -StartupType Manual -DisplayName 'ESC Hosting Panel Agent (Lab)'
```

Configure the required service-scoped environment using a protected local
administration process. The existing agent reads:

| Name | Purpose |
|---|---|
| ESC_AGENT_LAB_SERVICE | Set to 1 to enable local lab polling |
| ESC_AGENT_LAB_CLIENT_PFX | Absolute path to the lab client PFX |
| ESC_AGENT_LAB_CLIENT_PFX_PASSWORD | Secret required by the current PFX loader |
| ESC_AGENT_LAB_CA | Absolute path to the trusted lab CA |

Do not set ESC_AGENT_LAB_EXECUTE_IIS for ordinary transport verification.
Without this flag the local lab worker does not provision IIS; nevertheless
its current check mode claims jobs and reports needsAttention, so use an empty
or disposable queue. Leave all disposable-VM execution gates disabled except
during explicitly authorized QA exercises.

```powershell
Start-Service ESCPanelAgentLab
Get-Service ESCPanelAgentLab
Stop-Service ESCPanelAgentLab
```

Only change startup type to Automatic after QA has verified the service
identity, certificate access, shutdown, polling behavior and queue isolation:

```powershell
Set-Service ESCPanelAgentLab -StartupType Automatic
```

## Acceptance criteria

- Service starts and stops cleanly without an interactive console.
- Missing/invalid credentials do not enable polling.
- The panel observes telemetry and last-seen status for the enrolled server.
- Certificate replacement or revocation prevents subsequent authenticated requests.
- Expired or interrupted leases are quarantined, never automatically replayed.
- No private keys, passwords or bearer tokens are written to logs.
- No listener or firewall rule is exposed to a remote network.
- Production startup, remote mTLS and automatic certificate renewal remain
  separate gated work items.

## Removal

Stop and remove only the lab service using an elevated administrative session.
Do not automatically delete IIS resources, provisioning journals, certificates
or data directories; inspect them first and retain any necessary evidence.
```powershell
Stop-Service ESCPanelAgentLab
sc.exe delete ESCPanelAgentLab
```
