using System.Text.Json;
using Esc.Panel.Core;
using MySqlConnector;
namespace Esc.Panel.Data;
public sealed record ServerTelemetry(DateTime ReceivedUtc, AgentTelemetry Snapshot);
public sealed class MariaDbTelemetryStore(string connectionString)
{
    // Legacy lab callers retain the original overload; the HTTP agent route uses the authenticated overload.
    public Task<bool> PutAsync(string serverId, AgentTelemetry snapshot, CancellationToken token = default)
        => PutCoreAsync(serverId, snapshot, null, token);
    public Task<bool> PutAuthenticatedAsync(AgentIdentity identity, AgentTelemetry snapshot, CancellationToken token = default)
        => identity.Platform == "windows" && !string.IsNullOrEmpty(identity.CertificateSha256)
            ? PutCoreAsync(identity.ServerId, snapshot, identity.CertificateSha256, token)
            : Task.FromResult(false);
    private async Task<bool> PutCoreAsync(string serverId, AgentTelemetry snapshot, string? pin, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!ValidId(serverId) || !Valid(snapshot)) throw new ArgumentException("Invalid telemetry.");
        var json=JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (json.Length > 32768) throw new ArgumentException("Telemetry is too large.");
        await using var conn = MariaDbConnections.Create(connectionString); await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (pin is not null && !await MariaDbAgentStore.LockIdentityAsync(conn, tx, serverId, pin, token)) return false;
        await using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "INSERT INTO server_telemetry (server_id,received_utc,snapshot_json) SELECT server_id,UTC_TIMESTAMP(6),@json FROM hosting_servers WHERE server_id=@server AND enabled=1 ON DUPLICATE KEY UPDATE received_utc=VALUES(received_utc), snapshot_json=VALUES(snapshot_json)";
        command.Parameters.AddWithValue("@server", serverId); command.Parameters.AddWithValue("@json", json);
        var written = await command.ExecuteNonQueryAsync(token) > 0;
        if(written && pin is not null)
        {
            if (snapshot.DatabaseEngines is not null)
                foreach (var engine in snapshot.DatabaseEngines)
                {
                    await using var capability=conn.CreateCommand();
                    capability.Transaction=tx;
                    capability.CommandText=@"INSERT INTO server_database_catalog(server_id,engine,engine_version,enabled,updated_utc)
VALUES(@server,@engine,@version,1,UTC_TIMESTAMP(6))
ON DUPLICATE KEY UPDATE server_id=server_id";
                    capability.Parameters.AddWithValue("@server",serverId);
                    capability.Parameters.AddWithValue("@engine",engine.Engine);
                    capability.Parameters.AddWithValue("@version",engine.Version);
                    await capability.ExecuteNonQueryAsync(token);
                }
            await using var history=conn.CreateCommand();
            history.Transaction=tx;
            history.CommandText=@"INSERT INTO server_telemetry_history(server_id,bucket_utc,received_utc,snapshot_json)
SELECT server_id,CAST(DATE_FORMAT(received_utc,'%Y-%m-%d %H:%i:00') AS DATETIME),received_utc,@historyJson
FROM server_telemetry WHERE server_id=@server
ON DUPLICATE KEY UPDATE received_utc=VALUES(received_utc),snapshot_json=VALUES(snapshot_json)";
            history.Parameters.AddWithValue("@server",serverId);
            history.Parameters.AddWithValue("@historyJson",JsonSerializer.Serialize(snapshot.ForHistory(), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            await history.ExecuteNonQueryAsync(token);
            await using var cleanup=conn.CreateCommand();
            cleanup.Transaction=tx;
            cleanup.CommandText="DELETE FROM server_telemetry_history WHERE server_id=@server AND bucket_utc<DATE_SUB(UTC_TIMESTAMP(),INTERVAL 7 DAY) LIMIT 500";
            cleanup.Parameters.AddWithValue("@server",serverId);
            await cleanup.ExecuteNonQueryAsync(token);
        }
        await tx.CommitAsync(token);
        return written;
    }
    public async Task<ServerTelemetry?> GetForTenantAsync(string tenantId, string serverId, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || !ValidId(serverId)) throw new ArgumentException("Invalid identifier.");
        await using var conn = MariaDbConnections.Create(connectionString); await conn.OpenAsync(token);
        await using var command=conn.CreateCommand();
        command.CommandText="SELECT telemetry.received_utc,telemetry.snapshot_json FROM server_telemetry telemetry JOIN hosting_servers s ON s.server_id=telemetry.server_id AND s.enabled=1 JOIN tenant_servers t ON t.server_id=s.server_id WHERE t.tenant_id=@tenant AND s.server_id=@server";
        command.Parameters.AddWithValue("@tenant",tenantId); command.Parameters.AddWithValue("@server",serverId);
        await using var rows=await command.ExecuteReaderAsync(token);
        if(!await rows.ReadAsync(token)) return null;
        var snapshot=JsonSerializer.Deserialize<AgentTelemetry>(rows.GetString(1),new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new InvalidOperationException("Invalid stored telemetry.");
        return new(DateTime.SpecifyKind(rows.GetDateTime(0),DateTimeKind.Utc),snapshot.ForTenant());
    }
    private static bool ValidId(string? value) => value is { Length: >0 and <=128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    private static bool Valid(AgentTelemetry telemetry)
    {
        if (!AdvancedHostMetrics.IsValid(telemetry)) return false;
        if (telemetry.Host is null || telemetry.Services is null || telemetry.Services.Count != 2) return false;
        var allowedStates = new HashSet<string>(StringComparer.Ordinal) { "running", "stopped", "startPending", "stopPending", "continuePending", "pausePending", "paused", "notInstalled", "accessDenied", "unavailable", "unknown", "unsupported" };
        var serviceNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var service in telemetry.Services)
            if (service is null || service.Name is not ("W3SVC" or "WAS") || !serviceNames.Add(service.Name) || !allowedStates.Contains(service.State)) return false;
        if (telemetry.ServiceCatalog is { } catalog)
        {
            if (catalog.Count > 16) return false;
            var catalogNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var service in catalog)
                if (service is null || ServerServiceCatalog.Find(service.Name) is null || !catalogNames.Add(service.Name) || !allowedStates.Contains(service.State)) return false;
        }
        if (telemetry.UptimeSeconds is < 0 or > 315360000) return false;
        if (telemetry.DatabaseEngines is { } engines)
        {
            if (engines.Count > 3) return false;
            var engineNames=new HashSet<string>(StringComparer.Ordinal);
            foreach (var engine in engines)
                if (engine is null || engine.Engine is not ("sqlserver" or "mysql" or "mariadb") ||
                    !engineNames.Add(engine.Engine) || string.IsNullOrWhiteSpace(engine.Version) ||
                    engine.Version.Length>32 || engine.Version.Any(c=>!(char.IsAsciiLetterOrDigit(c)||c is '.' or '-' or '_')))
                    return false;
        }
        var value = telemetry.Host;
        if (string.IsNullOrWhiteSpace(value.MachineName) || value.MachineName.Length>128 || value.MachineName.Any(char.IsControl) || value.Disks is null || value.Disks.Count>32) return false;
        if (value.CpuPercent is { } cpu && (double.IsNaN(cpu) || double.IsInfinity(cpu) || cpu<0 || cpu>100)) return false;
        if (value.Memory is { } memory && (memory.TotalBytes==0 || memory.AvailableBytes>memory.TotalBytes)) return false;
        var names=new HashSet<string>(StringComparer.Ordinal);
        foreach(var disk in value.Disks)
            if (disk is null || string.IsNullOrWhiteSpace(disk.Name) || disk.Name.Length>128 || disk.Name.Any(char.IsControl) || !names.Add(disk.Name) || disk.TotalBytes<=0 || disk.AvailableBytes<0 || disk.AvailableBytes>disk.TotalBytes) return false;
        return true;
    }
}
