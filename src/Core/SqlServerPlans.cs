namespace Esc.Panel.Core;
public sealed record SqlProvisioningPlan(string DatabaseName, string LoginName, string CreateDatabaseSql, string CreateLoginSql, string CreateUserSql);
public static class SqlServerPlans
{
    // Planning only. No SQL is executed here, and rollback is deliberately not generated.
    public static SqlProvisioningPlan Create(Guid jobId)
    {
        if (jobId == Guid.Empty) throw new ArgumentException("A nonempty job ID is required.", nameof(jobId));
        var suffix = jobId.ToString("N");
        var database = "escd_" + suffix;
        var login = "escu_" + suffix;
        var createDb = $"CREATE DATABASE [{database}]";
        // The password is supplied as @password to the command; QUOTENAME safely escapes single quotes in the dynamic DDL.
        var createLogin = $"DECLARE @quoted nvarchar(258)=QUOTENAME(@password, CHAR(39)); IF @quoted IS NULL THROW 50000, 'Invalid password', 1; DECLARE @sql nvarchar(max)=N'CREATE LOGIN [{login}] WITH PASSWORD = N' + @quoted + N', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF'; EXEC sys.sp_executesql @sql;";
        var createUser = $"CREATE USER [{login}] FOR LOGIN [{login}]; ALTER ROLE [db_datareader] ADD MEMBER [{login}]; ALTER ROLE [db_datawriter] ADD MEMBER [{login}];";
        return new(database, login, createDb, createLogin, createUser);
    }
}
