using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

// Admin-only contact profiles for Customer and Reseller accounts. Authorization is re-checked against locked
// database rows in the same transaction as the read or write, and every change is audited without its values.
public sealed class MariaDbContactProfileStore(string connectionString)
{
    // Result: Forbidden (not an active admin session), NotFound (no such customer/reseller account), Success.
    public async Task<(AccountStateResult Result, ContactProfile? Profile)> GetAsync(Guid actorId, Guid sessionId, Guid accountId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return (AccountStateResult.Forbidden, null);
        if (await TargetRoleAsync(conn, tx, accountId, token) is null) return (AccountStateResult.NotFound, null);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT contact_name,email,company,phone,address,city,state_province,postal_code,country,extra_info,owner_description FROM account_contact_profiles WHERE account_id=@id";
        cmd.Parameters.AddWithValue("@id", accountId.ToString("D"));
        ContactProfile? profile = null;
        await using (var rows = await cmd.ExecuteReaderAsync(token))
            if (await rows.ReadAsync(token))
            {
                string? S(int i) => rows.IsDBNull(i) ? null : rows.GetString(i);
                profile = new(rows.GetString(0), rows.GetString(1), S(2), S(3), S(4), S(5), S(6), S(7), S(8), S(9), S(10));
            }
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, profile);
    }

    public async Task<AccountStateResult> PutAsync(Guid actorId, Guid sessionId, Guid accountId, ContactProfile input, CancellationToken token = default)
    {
        var profile = ContactProfile.Normalize(input); // throws ArgumentException for invalid input
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return AccountStateResult.Forbidden;
        var role = await TargetRoleAsync(conn, tx, accountId, token);
        if (role is null) return AccountStateResult.NotFound;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO account_contact_profiles (account_id,contact_name,email,company,phone,address,city,state_province,postal_code,country,extra_info,owner_description,updated_utc)
            VALUES (@id,@name,@email,@company,@phone,@address,@city,@state,@postal,@country,@extra,@owner,UTC_TIMESTAMP(6))
            ON DUPLICATE KEY UPDATE contact_name=VALUES(contact_name),email=VALUES(email),company=VALUES(company),phone=VALUES(phone),
              address=VALUES(address),city=VALUES(city),state_province=VALUES(state_province),postal_code=VALUES(postal_code),
              country=VALUES(country),extra_info=VALUES(extra_info),owner_description=VALUES(owner_description),updated_utc=VALUES(updated_utc)
            """;
        void P(string key, string? value) => cmd.Parameters.AddWithValue(key, (object?)value ?? DBNull.Value);
        P("@id", accountId.ToString("D")); P("@name", profile.ContactName); P("@email", profile.Email); P("@company", profile.Company);
        P("@phone", profile.Phone); P("@address", profile.Address); P("@city", profile.City); P("@state", profile.StateProvince);
        P("@postal", profile.PostalCode); P("@country", profile.Country); P("@extra", profile.ExtraInfo); P("@owner", profile.OwnerDescription);
        await cmd.ExecuteNonQueryAsync(token);
        await using var audit = conn.CreateCommand();
        audit.Transaction = tx;
        audit.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@id,UTC_TIMESTAMP(6),@actor,@action,@target,'success',@correlation)";
        audit.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
        audit.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        audit.Parameters.AddWithValue("@action", role == "Reseller" ? "reseller.contact.update" : "customer.contact.update");
        audit.Parameters.AddWithValue("@target", accountId.ToString("D"));
        audit.Parameters.AddWithValue("@correlation", Guid.NewGuid().ToString("D"));
        await audit.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    private static async Task<string?> TargetRoleAsync(MySqlConnection conn, MySqlTransaction tx, Guid accountId, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT role_name FROM panel_accounts WHERE account_id=@id AND role_name IN ('Customer','Reseller') FOR UPDATE";
        cmd.Parameters.AddWithValue("@id", accountId.ToString("D"));
        return await cmd.ExecuteScalarAsync(token) as string;
    }

    private static async Task<bool> AuthorizeAsync(MySqlConnection conn, MySqlTransaction tx, Guid actorId, Guid sessionId, CancellationToken token)
    {
        await using var account = conn.CreateCommand();
        account.Transaction = tx;
        account.CommandText = "SELECT account_id FROM panel_accounts WHERE account_id=@actor AND enabled=1 AND role_name='Admin' FOR UPDATE";
        account.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        if (await account.ExecuteScalarAsync(token) is null) return false;
        await using var session = conn.CreateCommand();
        session.Transaction = tx;
        session.CommandText = "SELECT session_id FROM panel_sessions WHERE account_id=@actor AND session_id=@session AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";
        session.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        session.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        return await session.ExecuteScalarAsync(token) is not null;
    }
}
