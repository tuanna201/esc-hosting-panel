using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record NoticeRecipient(Guid AccountId, string Username, string Email);
public sealed record NoticeAudience(IReadOnlyList<NoticeRecipient> Recipients, int WithoutEmail, bool TooMany);

// Read-only audience lookup for administrator announcements. Only enabled customer owner accounts (not sub-users) that
// have a contact e-mail receive mail; the caller re-checks the administrator session. Addresses are never logged.
public sealed class MariaDbNoticeStore(string connectionString)
{
    public async Task<NoticeAudience> AudienceAsync(bool all, IReadOnlyCollection<Guid>? accountIds, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        var filter = "";
        if (!all)
        {
            var ids = (accountIds ?? []).Distinct().Take(NoticeEmail.MaxRecipients + 1).ToList();
            if (ids.Count == 0) return new([], 0, false);
            filter = " AND a.account_id IN(" + string.Join(",", ids.Select((_, i) => "@i" + i)) + ")";
            for (var i = 0; i < ids.Count; i++) cmd.Parameters.AddWithValue("@i" + i, ids[i].ToString("D"));
        }
        cmd.CommandText = "SELECT a.account_id,a.username,p.email FROM panel_accounts a LEFT JOIN account_contact_profiles p ON p.account_id=a.account_id " +
            "WHERE a.role_name='Customer' AND a.parent_account_id IS NULL AND a.enabled=1" + filter + " ORDER BY a.username LIMIT " + (NoticeEmail.MaxRecipients * 5 + 1);
        var recipients = new List<NoticeRecipient>(); var without = 0; var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var rows = await cmd.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            var email = rows.IsDBNull(2) ? null : rows.GetString(2);
            if (!MailSettings.ValidAddress(email)) { without++; continue; }
            if (seen.Add(email!)) recipients.Add(new(Guid.Parse(rows.GetString(0)), rows.GetString(1), email!)); // one mail per address
        }
        return new(recipients, without, recipients.Count > NoticeEmail.MaxRecipients);
    }
}
