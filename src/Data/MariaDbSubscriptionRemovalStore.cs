using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record SubscriptionRemovalResult(Guid SubscriptionId,string Outcome,Guid? RemovalId=null);

/// <summary>
/// Admin-requested, paced subscription removal. Requesting suspends the subscription and records ordered steps.
/// <see cref="AdvanceAsync"/> performs at most one step per call and only for one removal at a time.
/// Steps: removeIis (existing, audited website operation) then purgeData (blocked: no agent executor yet).
/// </summary>
public sealed class MariaDbSubscriptionRemovalStore(string connectionString)
{
    public const int MaxAttempts = 3;

    public async Task<IReadOnlyList<SubscriptionRemovalResult>?> RequestRemovalAsync(Guid accountId,Guid sessionId,IReadOnlyList<Guid> subscriptionIds,TimeSpan grace,CancellationToken token=default)
    {
        if(subscriptionIds.Count is 0 or >100||subscriptionIds.Any(x=>x==Guid.Empty)||grace<TimeSpan.Zero||grace>TimeSpan.FromDays(7))throw new ArgumentException("Invalid removal.");
        var results=new List<SubscriptionRemovalResult>();var correlation=Guid.NewGuid();
        foreach(var id in subscriptionIds.Distinct())
        {
            var item=await RequestOneAsync(accountId,sessionId,id,grace,correlation,token);
            if(item is null)return null;
            results.Add(item);
        }
        return results;
    }

    private async Task<SubscriptionRemovalResult?> RequestOneAsync(Guid accountId,Guid sessionId,Guid subscriptionId,TimeSpan grace,Guid correlation,CancellationToken token)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await IsActiveAdminAsync(conn,tx,accountId,sessionId,token))return null;
        SubscriptionRemovalResult R(string outcome,Guid? removal=null)=>new(subscriptionId,outcome,removal);
        await using(var sub=conn.CreateCommand())
        {
            sub.Transaction=tx;sub.CommandText="SELECT removed_utc,removal_state FROM hosting_subscriptions WHERE subscription_id=@id FOR UPDATE";sub.Parameters.AddWithValue("@id",subscriptionId.ToString("D"));
            await using var r=await sub.ExecuteReaderAsync(token);
            if(!await r.ReadAsync(token)||!r.IsDBNull(0))return R("notFound");
            if(!r.IsDBNull(1))return R("alreadyRemoving");
        }
        await using(var leased=conn.CreateCommand())
        {
            leased.Transaction=tx;leased.CommandText=@"SELECT (SELECT COUNT(*) FROM provisioning_jobs WHERE subscription_id=@id AND state IN('queued','leased'))
+(SELECT COUNT(*) FROM website_operations o JOIN hosting_websites w ON w.site_id=o.site_id WHERE w.subscription_id=@id AND o.state IN('queued','leased','needsAttention'))";
            leased.Parameters.AddWithValue("@id",subscriptionId.ToString("D"));
            if(Convert.ToInt64(await leased.ExecuteScalarAsync(token))!=0)return R("conflict");
        }
        var sites=new List<Guid>();
        await using(var s=conn.CreateCommand())
        {
            s.Transaction=tx;s.CommandText="SELECT w.site_id FROM hosting_websites w WHERE w.subscription_id=@id AND w.deprovisioned_utc IS NULL ORDER BY w.site_id FOR UPDATE";s.Parameters.AddWithValue("@id",subscriptionId.ToString("D"));
            await using var r=await s.ExecuteReaderAsync(token);while(await r.ReadAsync(token))sites.Add(Guid.Parse(r.GetString(0)));
        }
        var removal=Guid.NewGuid();
        await using(var ins=conn.CreateCommand())
        {
            ins.Transaction=tx;ins.CommandText="INSERT INTO subscription_removals(removal_id,subscription_id,requested_by,state,not_before_utc,created_utc,updated_utc) VALUES(@r,@s,@a,'queued',DATE_ADD(UTC_TIMESTAMP(6),INTERVAL @grace MICROSECOND),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
            ins.Parameters.AddWithValue("@r",removal.ToString("D"));ins.Parameters.AddWithValue("@s",subscriptionId.ToString("D"));ins.Parameters.AddWithValue("@a",accountId.ToString("D"));ins.Parameters.AddWithValue("@grace",(long)grace.TotalMilliseconds*1000);
            try{await ins.ExecuteNonQueryAsync(token);}catch(MySqlException ex)when(ex.Number==1062){return R("alreadyRemoving");}
        }
        var no=0;
        foreach(var site in sites)
            foreach(var kind in new[]{"removeIis","purgeData"})
            {
                await using var step=conn.CreateCommand();step.Transaction=tx;
                step.CommandText="INSERT INTO subscription_removal_steps(removal_id,step_no,site_id,step_kind,state,not_before_utc,error_code) VALUES(@r,@n,@site,@kind,@state,UTC_TIMESTAMP(6),@err)";
                step.Parameters.AddWithValue("@r",removal.ToString("D"));step.Parameters.AddWithValue("@n",++no);step.Parameters.AddWithValue("@site",site.ToString("D"));step.Parameters.AddWithValue("@kind",kind);
                step.Parameters.AddWithValue("@state",kind=="purgeData"?"blocked":"pending");step.Parameters.AddWithValue("@err",kind=="purgeData"?"purge_executor_unavailable":(object)DBNull.Value);
                await step.ExecuteNonQueryAsync(token);
            }
        await using(var upd=conn.CreateCommand())
        {
            upd.Transaction=tx;upd.CommandText="UPDATE hosting_subscriptions SET status=CASE WHEN status='cancelled' THEN status ELSE 'suspended' END,removal_state='queued',updated_utc=UTC_TIMESTAMP(6) WHERE subscription_id=@id";
            upd.Parameters.AddWithValue("@id",subscriptionId.ToString("D"));await upd.ExecuteNonQueryAsync(token);
        }
        await AuditAsync(conn,tx,accountId,"hosting.subscription.removal.requested",subscriptionId.ToString("D"),correlation,token);
        await tx.CommitAsync(token);
        return R("requested",removal);
    }

    /// <summary>Runs at most one due step of one removal. Returns what happened, or null when nothing was due.</summary>
    public async Task<string?> AdvanceAsync(TimeSpan stepDelay,CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        // One removal at a time: a running removal blocks starting another.
        string removalId,subscriptionId,state;
        await using(var pick=conn.CreateCommand())
        {
            pick.Transaction=tx;pick.CommandText=@"SELECT removal_id,subscription_id,state FROM subscription_removals
WHERE state IN('queued','running') AND not_before_utc<=UTC_TIMESTAMP(6)
ORDER BY (state='running') DESC,created_utc LIMIT 1 FOR UPDATE SKIP LOCKED";
            await using var r=await pick.ExecuteReaderAsync(token);
            if(!await r.ReadAsync(token))return null;
            removalId=r.GetString(0);subscriptionId=r.GetString(1);state=r.GetString(2);
        }
        string? stepKind=null,stepSite=null,stepState=null,operationId=null;int stepNo=0,attempts=0;
        await using(var next=conn.CreateCommand())
        {
            next.Transaction=tx;next.CommandText=@"SELECT step_no,site_id,step_kind,state,operation_id,attempts FROM subscription_removal_steps
WHERE removal_id=@r AND state IN('pending','queued') AND not_before_utc<=UTC_TIMESTAMP(6) ORDER BY step_no LIMIT 1 FOR UPDATE";
            next.Parameters.AddWithValue("@r",removalId);
            await using var r=await next.ExecuteReaderAsync(token);
            if(await r.ReadAsync(token)){stepNo=r.GetInt32(0);stepSite=r.GetString(1);stepKind=r.GetString(2);stepState=r.GetString(3);operationId=r.IsDBNull(4)?null:r.GetString(4);attempts=r.GetInt32(5);}
        }
        if(stepKind is null)
        {
            // Nothing runnable: either all steps are finished/blocked, or the next step is still delayed.
            await using var open=conn.CreateCommand();open.Transaction=tx;
            open.CommandText="SELECT SUM(state IN('pending','queued')),SUM(state='blocked'),SUM(state='failed') FROM subscription_removal_steps WHERE removal_id=@r";open.Parameters.AddWithValue("@r",removalId);
            long pending,blocked,failed;await using(var r=await open.ExecuteReaderAsync(token)){await r.ReadAsync(token);pending=r.IsDBNull(0)?0:Convert.ToInt64(r.GetValue(0));blocked=r.IsDBNull(1)?0:Convert.ToInt64(r.GetValue(1));failed=r.IsDBNull(2)?0:Convert.ToInt64(r.GetValue(2));}
            if(pending>0){await tx.CommitAsync(token);return null;}
            var finalState=failed>0?"needsAttention":blocked>0?"waitingData":"completed";
            await SetRemovalStateAsync(conn,tx,removalId,subscriptionId,finalState,failed>0?"step_failed":blocked>0?"purge_executor_unavailable":null,token);
            await AuditAsync(conn,tx,Guid.Empty,"hosting.subscription.removal."+finalState,subscriptionId,Guid.Parse(removalId),token);
            await tx.CommitAsync(token);return finalState;
        }
        if(state=="queued")await SetRemovalStateAsync(conn,tx,removalId,subscriptionId,"running",null,token);
        string outcome;
        if(stepState=="pending")
        {
            var op=Guid.NewGuid();
            await using var ins=conn.CreateCommand();ins.Transaction=tx;
            ins.CommandText=@"INSERT INTO website_operations(operation_id,site_id,actor_id,operation_kind,operation_reason,state,idempotency_key,created_utc)
SELECT @op,@site,r.requested_by,'removeIis','subscription','queued',@key,UTC_TIMESTAMP(6) FROM subscription_removals r WHERE r.removal_id=@r";
            ins.Parameters.AddWithValue("@op",op.ToString("D"));ins.Parameters.AddWithValue("@site",stepSite!);ins.Parameters.AddWithValue("@r",removalId);
            ins.Parameters.AddWithValue("@key","removal-"+removalId.Replace("-","")+"-"+stepNo+"-"+(attempts+1));
            try
            {
                await ins.ExecuteNonQueryAsync(token);
                await UpdateStepAsync(conn,tx,removalId,stepNo,"queued",op.ToString("D"),attempts+1,null,TimeSpan.Zero,token);
                outcome="operationQueued";
            }
            catch(MySqlException ex)when(ex.Number is 1062 or 1452 or 1048)
            {
                // Another operation is active on this site (or the column set differs): retry later without using an attempt.
                await UpdateStepAsync(conn,tx,removalId,stepNo,"pending",null,attempts,"site_busy",stepDelay,token);
                outcome="siteBusy";
            }
        }
        else
        {
            string? opState=null;
            await using(var q=conn.CreateCommand())
            {q.Transaction=tx;q.CommandText="SELECT state FROM website_operations WHERE operation_id=@op";q.Parameters.AddWithValue("@op",operationId);opState=await q.ExecuteScalarAsync(token) as string;}
            if(opState=="succeeded")
            {
                await UpdateStepAsync(conn,tx,removalId,stepNo,"done",operationId,attempts,null,stepDelay,token,finished:true);
                await AuditAsync(conn,tx,Guid.Empty,"hosting.subscription.removal.iis_removed",stepSite!,Guid.Parse(removalId),token);
                outcome="stepDone";
            }
            else if(opState is null||opState=="needsAttention"||opState=="failed")
            {
                if(attempts>=MaxAttempts)
                {
                    await UpdateStepAsync(conn,tx,removalId,stepNo,"failed",operationId,attempts,"operation_"+(opState??"missing"),TimeSpan.Zero,token,finished:true);
                    await SetRemovalStateAsync(conn,tx,removalId,subscriptionId,"needsAttention","step_failed",token);
                    await AuditAsync(conn,tx,Guid.Empty,"hosting.subscription.removal.needs_attention",stepSite!,Guid.Parse(removalId),token);
                    outcome="needsAttention";
                }
                else
                {
                    await UpdateStepAsync(conn,tx,removalId,stepNo,"pending",null,attempts,"operation_"+(opState??"missing"),TimeSpan.FromTicks(stepDelay.Ticks*(attempts+1)),token);
                    outcome="retryScheduled";
                }
            }
            else outcome="waiting";
        }
        await tx.CommitAsync(token);
        return outcome;
    }

    private static async Task UpdateStepAsync(MySqlConnection conn,MySqlTransaction tx,string removal,int step,string state,string? operation,int attempts,string? error,TimeSpan delay,CancellationToken token,bool finished=false)
    {
        await using var c=conn.CreateCommand();c.Transaction=tx;
        c.CommandText=@"UPDATE subscription_removal_steps SET state=@state,operation_id=@op,attempts=@attempts,error_code=@err,
started_utc=COALESCE(started_utc,UTC_TIMESTAMP(6)),finished_utc=CASE WHEN @finished THEN UTC_TIMESTAMP(6) ELSE NULL END,
not_before_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL @delay MICROSECOND) WHERE removal_id=@r AND step_no=@n";
        c.Parameters.AddWithValue("@state",state);c.Parameters.AddWithValue("@op",(object?)operation??DBNull.Value);c.Parameters.AddWithValue("@attempts",attempts);c.Parameters.AddWithValue("@err",(object?)error??DBNull.Value);
        c.Parameters.AddWithValue("@finished",finished);c.Parameters.AddWithValue("@delay",(long)delay.TotalMilliseconds*1000);c.Parameters.AddWithValue("@r",removal);c.Parameters.AddWithValue("@n",step);
        await c.ExecuteNonQueryAsync(token);
    }

    private static async Task SetRemovalStateAsync(MySqlConnection conn,MySqlTransaction tx,string removal,string subscription,string state,string? error,CancellationToken token)
    {
        await using var c=conn.CreateCommand();c.Transaction=tx;
        c.CommandText=@"UPDATE subscription_removals SET state=@s,error_code=@e,updated_utc=UTC_TIMESTAMP(6),is_active=CASE WHEN @s='completed' THEN NULL ELSE 1 END,finished_utc=CASE WHEN @s='completed' THEN UTC_TIMESTAMP(6) ELSE finished_utc END WHERE removal_id=@r;
UPDATE hosting_subscriptions SET removal_state=CASE WHEN @s='completed' THEN NULL ELSE @s END,
 status=CASE WHEN @s='completed' THEN 'cancelled' ELSE status END,removed_utc=CASE WHEN @s='completed' THEN UTC_TIMESTAMP(6) ELSE removed_utc END,updated_utc=UTC_TIMESTAMP(6) WHERE subscription_id=@sub";
        c.Parameters.AddWithValue("@s",state);c.Parameters.AddWithValue("@e",(object?)error??DBNull.Value);c.Parameters.AddWithValue("@r",removal);c.Parameters.AddWithValue("@sub",subscription);
        await c.ExecuteNonQueryAsync(token);
    }

    private static async Task<bool> IsActiveAdminAsync(MySqlConnection conn,MySqlTransaction tx,Guid account,Guid session,CancellationToken token)
    {
        await using var c=conn.CreateCommand();c.Transaction=tx;
        c.CommandText=@"SELECT a.account_id FROM panel_accounts a JOIN panel_sessions s ON s.account_id=a.account_id
WHERE a.account_id=@a AND a.role_name='Admin' AND a.enabled=1 AND s.session_id=@s AND s.revoked_utc IS NULL AND s.expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";
        c.Parameters.AddWithValue("@a",account.ToString("D"));c.Parameters.AddWithValue("@s",session.ToString("D"));
        return await c.ExecuteScalarAsync(token) is not null;
    }

    private static async Task AuditAsync(MySqlConnection conn,MySqlTransaction tx,Guid actor,string action,string target,Guid correlation,CancellationToken token)
    {
        await using var a=conn.CreateCommand();a.Transaction=tx;
        a.CommandText="INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES(@e,UTC_TIMESTAMP(6),@a,@action,@target,'success',@c)";
        a.Parameters.AddWithValue("@e",Guid.NewGuid().ToString("D"));a.Parameters.AddWithValue("@a",actor==Guid.Empty?"system":actor.ToString("D"));a.Parameters.AddWithValue("@action",action);a.Parameters.AddWithValue("@target",target);a.Parameters.AddWithValue("@c",correlation.ToString("D"));
        await a.ExecuteNonQueryAsync(token);
    }
}
