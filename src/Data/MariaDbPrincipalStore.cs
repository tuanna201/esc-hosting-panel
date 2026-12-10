using System.Data;
using Esc.Panel.Core;
using MySqlConnector;
namespace Esc.Panel.Data;
public sealed class MariaDbPrincipalStore(string connectionString)
{
    // Read authoritative role and tenant assignments together. Caller must already authenticate the account ID.
    public async Task<AccessPrincipal?> LoadAsync(Guid accountId, CancellationToken token = default)
    {
        if (accountId == Guid.Empty) return null;
        await using var connection = MariaDbConnections.Create(connectionString);
        await connection.OpenAsync(token);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await using var account = connection.CreateCommand();
        account.Transaction = tx;
        account.CommandText = "SELECT role_name,enabled FROM panel_accounts WHERE account_id=@id";
        account.Parameters.AddWithValue("@id", accountId.ToString("D"));
        string? role = null;
        bool enabled = false;
        await using (var row = await account.ExecuteReaderAsync(token))
        {
            if (await row.ReadAsync(token)) { role = row.GetString(0); enabled = row.GetBoolean(1); }
        }
        if (!enabled || !Enum.TryParse<PanelRole>(role, false, out var parsed) || !Enum.IsDefined(parsed) || !string.Equals(role, parsed.ToString(), StringComparison.Ordinal)) return null;
        await using var memberships = connection.CreateCommand();
        memberships.Transaction = tx;
        memberships.CommandText = "SELECT tenant_id FROM account_tenants WHERE account_id=@id";
        memberships.Parameters.AddWithValue("@id", accountId.ToString("D"));
        var tenantIds = new HashSet<string>(StringComparer.Ordinal);
        await using (var rows = await memberships.ExecuteReaderAsync(token))
            while (await rows.ReadAsync(token)) tenantIds.Add(rows.GetString(0));
        await tx.CommitAsync(token);
        return new(accountId.ToString("D"), parsed, tenantIds);
    }
}
