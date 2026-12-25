using MySqlConnector;

namespace Esc.Panel.Agent;

internal enum MySqlLabOutcome { Rejected, Created, NeedsAttention }
internal sealed record MySqlLabResult(MySqlLabOutcome Outcome,string Stage,string DatabaseName,string LoginName);

internal static class MySqlLabProvisioner
{
    internal static async Task<MySqlLabResult> CreateAsync(Guid databaseId,string engine,string connectionString,string password,bool acknowledgeDisposableVm,CancellationToken token=default)
    {
        var suffix=databaseId.ToString("N");
        var database="escd_"+suffix;
        var login="escu_"+suffix;
        if(!acknowledgeDisposableVm||engine is not ("mysql" or "mariadb")||password.Length is <16 or >128||password.Any(char.IsControl))
            return new(MySqlLabOutcome.Rejected,"input",database,login);

        MySqlConnectionStringBuilder builder;
        try{builder=new MySqlConnectionStringBuilder(connectionString);}
        catch(ArgumentException){return new(MySqlLabOutcome.Rejected,"connection",database,login);}
        if(!(builder.Server.Equals("127.0.0.1",StringComparison.Ordinal)||builder.Server.Equals("localhost",StringComparison.OrdinalIgnoreCase))||builder.Port==0)
            return new(MySqlLabOutcome.Rejected,"connection",database,login);
        builder.Database="";
        builder.Pooling=false;
        builder.ConnectionTimeout=10;
        builder.SslMode=MySqlSslMode.Required;
        var changed=false;var stage="connect";
        try
        {
            await using var conn=new MySqlConnection(builder.ConnectionString);
            await conn.OpenAsync(token);

            stage="preflight";
            await using(var pre=conn.CreateCommand())
            {
                pre.CommandText="SELECT (SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME=@db),(SELECT COUNT(*) FROM mysql.user WHERE User=@login AND Host='localhost')";
                pre.Parameters.AddWithValue("@db",database);pre.Parameters.AddWithValue("@login",login);
                await using var r=await pre.ExecuteReaderAsync(token);
                if(!await r.ReadAsync(token)||r.GetInt64(0)!=0||r.GetInt64(1)!=0)return new(MySqlLabOutcome.Rejected,stage,database,login);
            }

            stage="create-database";changed=true;
            await using(var createDb=conn.CreateCommand())
            {
                createDb.CommandText=$"CREATE DATABASE `{database}` CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
                await createDb.ExecuteNonQueryAsync(token);
            }

            stage="create-user";
            await using(var createUser=conn.CreateCommand())
            {
                createUser.CommandText=$"CREATE USER '{login}'@'localhost' IDENTIFIED BY @password";
                createUser.Parameters.AddWithValue("@password",password);
                await createUser.ExecuteNonQueryAsync(token);
            }

            stage="grant";
            await using(var grant=conn.CreateCommand())
            {
                grant.CommandText=$"GRANT ALL PRIVILEGES ON `{database}`.* TO '{login}'@'localhost'";
                await grant.ExecuteNonQueryAsync(token);
            }

            stage="verify";
            await using(var verify=conn.CreateCommand())
            {
                verify.CommandText="SELECT (SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME=@db),(SELECT COUNT(*) FROM mysql.user WHERE User=@login AND Host='localhost')";
                verify.Parameters.AddWithValue("@db",database);verify.Parameters.AddWithValue("@login",login);
                await using var r=await verify.ExecuteReaderAsync(token);
                if(!await r.ReadAsync(token)||r.GetInt64(0)!=1||r.GetInt64(1)!=1)return new(MySqlLabOutcome.NeedsAttention,stage,database,login);
            }
            return new(MySqlLabOutcome.Created,"verified",database,login);
        }
        catch
        {
            return new(changed?MySqlLabOutcome.NeedsAttention:MySqlLabOutcome.Rejected,stage,database,login);
        }
    }
}
