using MySqlConnector;

namespace Esc.Panel.Data;

public static class MariaDbConnections
{
    // Panel identifiers are persisted as text. MySqlConnector 3 can otherwise map
    // CHAR(36) to Guid, changing both GetString and ExecuteScalar semantics.
    public static MySqlConnection Create(string connectionString)
    {
        var options=new MySqlConnectionStringBuilder(connectionString){GuidFormat=MySqlGuidFormat.None};
        return new MySqlConnection(options.ConnectionString);
    }
}
