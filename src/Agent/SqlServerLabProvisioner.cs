using System.Data;
using Esc.Panel.Core;
using Microsoft.Data.SqlClient;
namespace Esc.Panel.Agent;
internal enum SqlLabOutcome { Rejected, Created, NeedsAttention }
internal sealed record SqlLabResult(SqlLabOutcome Outcome, string Stage, string DatabaseName, string LoginName);
// Not wired to the worker or any endpoint. Use only after review on an isolated VM with disposable SQL Server.
internal static class SqlServerLabProvisioner
{
    internal static async Task<SqlLabResult> CreateAsync(Guid jobId, string connectionString, string password, bool acknowledgeDisposableVm, CancellationToken token = default)
    {
        var plan=SqlServerPlans.Create(jobId);
        if (!acknowledgeDisposableVm || string.IsNullOrEmpty(password) || password.Length is < 16 or > 128 || password.Any(char.IsControl)) return new(SqlLabOutcome.Rejected,"input",plan.DatabaseName,plan.LoginName);
        SqlConnectionStringBuilder builder;
        try { builder=new SqlConnectionStringBuilder(connectionString); }
        catch (ArgumentException) { return new(SqlLabOutcome.Rejected,"connection",plan.DatabaseName,plan.LoginName); }
        // A local SQL instance only; this cannot prove that the machine is disposable.
        if (!string.IsNullOrEmpty(builder.AttachDBFilename) || builder.UserInstance) return new(SqlLabOutcome.Rejected,"connection",plan.DatabaseName,plan.LoginName);
        var source=builder.DataSource;
        if (!(source.Equals("localhost",StringComparison.OrdinalIgnoreCase) || source.StartsWith("localhost\\",StringComparison.OrdinalIgnoreCase) || source.Equals("127.0.0.1",StringComparison.Ordinal))) return new(SqlLabOutcome.Rejected,"connection",plan.DatabaseName,plan.LoginName);
        builder.InitialCatalog="master"; builder.Encrypt=true; builder.TrustServerCertificate=false; builder.PersistSecurityInfo=false; builder.Pooling=false; builder.Enlist=false; builder.MultipleActiveResultSets=false; builder.ConnectTimeout=10; builder.ApplicationIntent=ApplicationIntent.ReadWrite;
        var stage="connect"; var mayHaveChanged=false;
        try {
            await using var master=new SqlConnection(builder.ConnectionString); await master.OpenAsync(token);
            await using (var check=master.CreateCommand()) {
                check.CommandText="SELECT TRY_CONVERT(int,SERVERPROPERTY('ProductMajorVersion')), DB_ID(@db), SUSER_ID(@login)";
                check.Parameters.Add("@db",SqlDbType.NVarChar,128).Value=plan.DatabaseName; check.Parameters.Add("@login",SqlDbType.NVarChar,128).Value=plan.LoginName;
                await using var reader=await check.ExecuteReaderAsync(token);
                if (!await reader.ReadAsync(token) || reader.IsDBNull(0) || reader.GetInt32(0)<14 || !reader.IsDBNull(1) || !reader.IsDBNull(2)) return new(SqlLabOutcome.Rejected,"preflight",plan.DatabaseName,plan.LoginName);
            }
            stage="create-database"; mayHaveChanged=true;
            await using (var create=master.CreateCommand()) { create.CommandText=plan.CreateDatabaseSql; await create.ExecuteNonQueryAsync(token); }
            stage="create-login";
            await using (var login=master.CreateCommand()) { login.CommandText=plan.CreateLoginSql; login.Parameters.Add("@password",SqlDbType.NVarChar,128).Value=password; await login.ExecuteNonQueryAsync(token); }
            stage="create-user";
            var tenantBuilder=new SqlConnectionStringBuilder(builder.ConnectionString) { InitialCatalog=plan.DatabaseName };
            await using var tenant=new SqlConnection(tenantBuilder.ConnectionString); await tenant.OpenAsync(token);
            await using (var user=tenant.CreateCommand()) { user.CommandText=plan.CreateUserSql; await user.ExecuteNonQueryAsync(token); }
            stage="verify";
            await using (var verify=tenant.CreateCommand()) {
                verify.CommandText="SELECT DATABASE_PRINCIPAL_ID(@name), IS_ROLEMEMBER(N'db_datareader',@name), IS_ROLEMEMBER(N'db_datawriter',@name), IS_ROLEMEMBER(N'db_owner',@name), CASE WHEN EXISTS (SELECT 1 FROM sys.database_principals WHERE name=@name AND sid=SUSER_SID(@name)) THEN 1 ELSE 0 END";
                verify.Parameters.Add("@name",SqlDbType.NVarChar,128).Value=plan.LoginName;
                await using var reader=await verify.ExecuteReaderAsync(token);
                if (!await reader.ReadAsync(token) || reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2) || reader.IsDBNull(3) || reader.IsDBNull(4) || reader.GetInt32(1)!=1 || reader.GetInt32(2)!=1 || reader.GetInt32(3)!=0 || reader.GetInt32(4)!=1) return new(SqlLabOutcome.NeedsAttention,stage,plan.DatabaseName,plan.LoginName);
            }
            return new(SqlLabOutcome.Created,"verified",plan.DatabaseName,plan.LoginName);
        } catch (Exception) {
            // CREATE DATABASE is not transactionally reversible here. Never drop a possibly user-owned resource.
            return new(mayHaveChanged ? SqlLabOutcome.NeedsAttention : SqlLabOutcome.Rejected,stage,plan.DatabaseName,plan.LoginName);
        }
    }
}
