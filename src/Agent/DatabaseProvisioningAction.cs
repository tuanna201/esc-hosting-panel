using System.Security.Cryptography;

namespace Esc.Panel.Agent;

internal static class DatabaseProvisioningAction
{
    internal sealed record Result(bool Success,string? Password,string? ErrorCode);

    internal static async Task<Result> ExecuteAsync(Guid databaseId,string engine,string expectedDatabase,string expectedLogin,int quotaMb,CancellationToken token)
    {
        if(Environment.GetEnvironmentVariable("ESC_AGENT_LAB_DATABASES")!="DISPOSABLE_VM_ONLY")
            throw new InvalidOperationException("Database lab gate is disabled.");
        if(databaseId==Guid.Empty||engine is not ("sqlserver" or "mysql" or "mariadb")||quotaMb is <64 or >10240)
            throw new ArgumentException("Invalid database provisioning request.");
        var suffix=databaseId.ToString("N");
        if(expectedDatabase!="escd_"+suffix||expectedLogin!="escu_"+suffix)
            throw new InvalidOperationException("Database names do not match the managed identifier.");

        var password=CreatePassword();
        if(engine=="sqlserver")
        {
            if(Environment.GetEnvironmentVariable("ESC_SQL_LAB_CONFIRM")!="DISPOSABLE_VM_ONLY")
                return new(false,null,"sqlserver-gate-disabled");
            var connection=Environment.GetEnvironmentVariable("ESC_SQL_LAB_CONNECTION");
            if(string.IsNullOrWhiteSpace(connection))return new(false,null,"sqlserver-connection-missing");
            var result=await SqlServerLabProvisioner.CreateAsync(databaseId,connection,password,true,token);
            if(result.Outcome!=SqlLabOutcome.Created||result.DatabaseName!=expectedDatabase||result.LoginName!=expectedLogin)
                return new(false,null,result.Outcome==SqlLabOutcome.NeedsAttention?"sqlserver-needs-attention":"sqlserver-rejected");
            return new(true,password,null);
        }

        if(Environment.GetEnvironmentVariable("ESC_MYSQL_LAB_CONFIRM")!="DISPOSABLE_VM_ONLY")
            return new(false,null,"mysql-gate-disabled");
        var mysqlConnection=Environment.GetEnvironmentVariable("ESC_MYSQL_LAB_CONNECTION");
        if(string.IsNullOrWhiteSpace(mysqlConnection))return new(false,null,"mysql-connection-missing");
        var mysql=await MySqlLabProvisioner.CreateAsync(databaseId,engine,mysqlConnection,password,true,token);
        if(mysql.Outcome!=MySqlLabOutcome.Created||mysql.DatabaseName!=expectedDatabase||mysql.LoginName!=expectedLogin)
            return new(false,null,mysql.Outcome==MySqlLabOutcome.NeedsAttention?"mysql-needs-attention":"mysql-rejected");
        return new(true,password,null);
    }

    private static string CreatePassword()
    {
        const string chars="ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^&*-_";
        var bytes=RandomNumberGenerator.GetBytes(48);
        try{
            var output=new char[48];
            for(var i=0;i<output.Length;i++)output[i]=chars[bytes[i]%chars.Length];
            return new string(output);
        }finally{CryptographicOperations.ZeroMemory(bytes);}
    }
}
