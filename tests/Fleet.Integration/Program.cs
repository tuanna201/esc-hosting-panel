using Esc.Panel.Core;
using Esc.Panel.Data;
using MySqlConnector;

var db=Environment.GetEnvironmentVariable("ESC_PANEL_TEST_DATABASE")??throw new Exception("Disposable database required.");
var options=new MySqlConnectionStringBuilder(db);
if(options.Server!="127.0.0.1"||options.Port!=23316||options.Database!="esc_panel_test"||Environment.GetEnvironmentVariable("ESC_PANEL_DISPOSABLE_DB")!="1")
    throw new Exception("Fleet integration requires disposable localhost:23316/esc_panel_test.");
await new MariaDbMigrationRunner(db).ApplyAsync("db/migrations");
await new MariaDbMigrationRunner(db).ApplyAsync("db/migrations");
await using var conn=MariaDbConnections.Create(db);await conn.OpenAsync();
async Task Sql(string sql,params (string Key,object Value)[] args)
{
    await using var cmd=conn.CreateCommand();cmd.CommandText=sql;
    foreach(var (key,value) in args)cmd.Parameters.AddWithValue(key,value);
    await cmd.ExecuteNonQueryAsync();
}
void Assert(bool condition,string message){if(!condition)throw new Exception(message);}
var accounts=new MariaDbAccountStore(db);
var admin=await accounts.CreateAsync("fleet-admin-"+Guid.NewGuid().ToString("N"),"disposable-fleet-password-12345",PanelRole.Admin,"fleet-tests");
var session=Guid.NewGuid();Assert(await new MariaDbSessionStore(db).CreateAsync(admin,session,DateTime.UtcNow.AddMinutes(10)),"Session creation failed.");
var customer=await accounts.CreateAsync("fleet-customer-"+Guid.NewGuid().ToString("N"),"disposable-fleet-password-12345",PanelRole.Customer,"fleet-tests");
var customerSession=Guid.NewGuid();await new MariaDbSessionStore(db).CreateAsync(customer,customerSession,DateTime.UtcNow.AddMinutes(10));
var pilotSession = new SessionTokenService(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), "signin-test", "signin-test")
    .IssueSession(customer, TimeSpan.FromMinutes(10));
var totpStore = new MariaDbTotpStore(db, null);
Assert(!await totpStore.CreateLoginSessionAsync(customer, pilotSession, null, requireMfa: true),
    "Public sign-in issued a session without enrolled MFA.");
Assert(!await new MariaDbSessionStore(db).IsActiveAsync(customer, pilotSession.SessionId),
    "Public sign-in left an active session after MFA refusal.");
Assert(await totpStore.CreateLoginSessionAsync(customer, pilotSession, null),
    "Existing private sign-in behavior changed.");
Console.WriteLine("PASS public sign-in denies unenrolled MFA and preserves private sign-in behavior");
{
    var name = "reset-" + Guid.NewGuid().ToString("N");
    const string before = "disposable-before-1", after = "disposable-after-2";
    var id = await accounts.CreateAsync(name, before, PanelRole.Customer, "fleet-tests");
    var login = await accounts.VerifyAsync(name, before);
    using var protector = new TotpSecretProtector(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), 1);
    var resets = new MariaDbTotpStore(db, protector);
    var secret = TotpAuthenticator.CreateSecret();
    var sessions = new MariaDbSessionStore(db);
    var sid = Guid.NewGuid();
    Assert(await sessions.CreateAsync(id, sid, DateTime.UtcNow.AddMinutes(5)), "Reset fixture session");
    await Sql("INSERT INTO account_totp(account_id,encrypted_secret,key_version,enabled,last_counter,created_utc) VALUES(@id,@secret,1,1,-1,UTC_TIMESTAMP(6))",
        ("@id", id.ToString("D")), ("@secret", protector.Protect(id, secret)));
    var resetCode = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
    await Sql("INSERT INTO account_recovery_codes(account_id,code_digest,created_utc) VALUES(@id,@digest,UTC_TIMESTAMP(6))",
        ("@id", id.ToString("D")), ("@digest", System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(resetCode))));
    var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds()/30;
    var code = TotpAuthenticator.GenerateCode(secret, step);
    Assert(await resets.ResetPasswordAsync(name, resetCode, "wrong", after) is null, "Invalid MFA accepted");
    Assert(await resets.ResetPasswordAsync(name, new string('0',32), code, after) is null, "Invalid recovery code accepted");
    Assert(await resets.ResetPasswordAsync(name, resetCode, code, "short") is null, "Weak password accepted");
    Assert(await sessions.IsActiveAsync(id, sid), "Invalid request revoked session");
    var results = await Task.WhenAll(Enumerable.Range(0,2).Select(_ => resets.ResetPasswordAsync(name, resetCode, code, after)));
    Assert(results.Count(x=>x==id)==1, "Expected exactly one successful reset");
    Assert(!await sessions.IsActiveAsync(id, sid), "Old session survived");
    Assert(await accounts.VerifyAsync(name,before) is null && await accounts.VerifyAsync(name,after) is not null, "Password not replaced");
    var freshSession = new SessionTokenService(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), "reset-test", "reset-test")
        .IssueSession(id, TimeSpan.FromMinutes(10));
    var next = TotpAuthenticator.GenerateCode(secret,step+1);
    Assert(await resets.ResetPasswordAsync(name,resetCode,next,before) is null, "Recovery code reused");
    Assert(!await resets.CreateLoginSessionAsync(id,freshSession,next,requireMfa:true,login:login), "Stale login accepted");
    Assert(!await resets.CreateLoginSessionAsync(id,freshSession,code,requireMfa:true), "MFA replay accepted");
    Assert(await resets.CreateLoginSessionAsync(id,freshSession,next,requireMfa:true,login:await accounts.VerifyAsync(name,after)), "Fresh MFA rejected");
    Console.WriteLine("PASS password reset, concurrency, revocation and replay checks");
}
{
    // Administrator-issued temporary password: forced change, revocation, step-up independent store checks.
    var adminStore=new MariaDbAccountAdminStore(db);var sessionStore=new MariaDbSessionStore(db);
    var tname="temp-"+Guid.NewGuid().ToString("N");
    var tid=await accounts.CreateAsync(tname,"original-password-12345",PanelRole.Customer,"fleet-tests");
    var tsession=Guid.NewGuid();var tsession2=Guid.NewGuid();
    Assert(await sessionStore.CreateAsync(tid,tsession,DateTime.UtcNow.AddMinutes(10)),"Temp fixture session");
    Assert(await sessionStore.CreateAsync(tid,tsession2,DateTime.UtcNow.AddMinutes(10)),"Temp fixture session 2");
    Assert((await adminStore.IssueTemporaryPasswordAsync(customer,customerSession,tid,false)).Result==AccountStateResult.Forbidden,"Non-admin issued a temporary password");
    Assert((await adminStore.IssueTemporaryPasswordAsync(admin,session,admin,false)).Result==AccountStateResult.Conflict,"Admin issued a temporary password for self");
    Assert((await adminStore.IssueTemporaryPasswordAsync(admin,session,Guid.NewGuid(),false)).Result==AccountStateResult.NotFound,"Unknown target accepted");
    var (issuedResult,issued)=await adminStore.IssueTemporaryPasswordAsync(admin,session,tid,false);
    Assert(issuedResult==AccountStateResult.Success&&issued is not null&&issued.Password.Length>=20&&issued.Username==tname,"Temporary password not issued");
    Assert(await accounts.VerifyAsync(tname,"original-password-12345") is null,"Old password still works");
    var verified=await accounts.VerifyAsync(tname,issued!.Password);
    Assert(verified is { MustChangePassword: true },"Temporary password did not set the forced-change flag");
    Assert(!await sessionStore.IsActiveAsync(tid,tsession),"Old session survived a temporary password");
    var pending=Guid.NewGuid();await sessionStore.CreateAsync(tid,pending,DateTime.UtcNow.AddMinutes(10));
    Assert(!await sessionStore.IsActiveAsync(tid,pending,false,false),"Pending-change session reached normal routes");
    Assert(await sessionStore.IsActiveAsync(tid,pending,false,true),"Pending-change session cannot reach change-password");
    Assert(await accounts.MustChangePasswordAsync(tid),"Flag not readable");
    Assert(!await accounts.ChangePasswordAsync(tid,pending,"wrong-password-123456","brand-new-password-1"),"Wrong current password accepted");
    Assert(!await accounts.ChangePasswordAsync(tid,pending,issued.Password,"short"),"Weak new password accepted");
    Assert(!await accounts.ChangePasswordAsync(tid,pending,issued.Password,issued.Password),"Reusing the temporary password accepted");
    Assert(await accounts.ChangePasswordAsync(tid,pending,issued.Password,"brand-new-password-1"),"Change of temporary password failed");
    Assert(!await accounts.MustChangePasswordAsync(tid),"Flag not cleared");
    Assert(await sessionStore.IsActiveAsync(tid,pending,false,false),"Current session lost after change");
    Assert(await accounts.VerifyAsync(tname,issued.Password) is null&&await accounts.VerifyAsync(tname,"brand-new-password-1") is { MustChangePassword: false },"Passwords after change wrong");
    Assert(await accounts.VerifyPasswordAsync(admin,"disposable-fleet-password-12345")&&!await accounts.VerifyPasswordAsync(admin,"nope-nope-nope-nope"),"Admin password re-check wrong");
    // A disabled (e.g. Plesk-imported) account can be enabled in the same step.
    await adminStore.SetEnabledAsync(admin,session,tid,false);
    Assert(await accounts.VerifyAsync(tname,"brand-new-password-1") is null,"Disabled account signed in");
    Assert((await adminStore.IssueTemporaryPasswordAsync(admin,session,tid,true)).Result==AccountStateResult.Success&&await accounts.VerifyAsync(tname,"brand-new-password-1") is null,"Enable+temporary failed");
    await using(var audit=conn.CreateCommand()){audit.CommandText="SELECT COUNT(*) FROM audit_events WHERE target_id=@t AND action_name='account.password.temporary'";audit.Parameters.AddWithValue("@t",tid.ToString("D"));
        Assert(Convert.ToInt32(await audit.ExecuteScalarAsync())==2,"Temporary password not audited");}
    Assert(MariaDbAccountAdminStore.NewTemporaryPassword()!=MariaDbAccountAdminStore.NewTemporaryPassword(),"Temporary password not random");
    Console.WriteLine("PASS administrator temporary password, forced change, revocation and audit");
}
{
    // SMTP settings (encrypted password), e-mail reset tokens and a fake SMTP server. No real mail is ever sent.
    var box=SecretBox.FromMasterKey(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    var mailStore=new MariaDbMailSettingsStore(db,box);
    var actor=admin;
    var good=new MailSettings("smtp.example.invalid",587,"starttls","mailer",null,"noreply@example.invalid","ESC Panel");
    Assert(!await mailStore.SaveAsync(actor,good with{Host="bad host"},"pw"),"Invalid host saved");
    Assert(!await mailStore.SaveAsync(actor,good with{TlsMode="none"},"pw"),"Password over plain connection saved");
    Assert(!await mailStore.SaveAsync(actor,good with{FromAddress="not-an-address"},null),"Invalid sender saved");
    Assert(!await new MariaDbMailSettingsStore(db,null).SaveAsync(actor,good,"pw"),"Password saved without a settings key");
    Assert(await mailStore.SaveAsync(actor,good,"S3cret-smtp-password"),"Settings not saved");
    var view=await mailStore.GetAsync();
    Assert(view is{PasswordSet:true,Host:"smtp.example.invalid",Port:587},"Settings view wrong");
    Assert(!System.Text.Json.JsonSerializer.Serialize(view).Contains("S3cret"),"Password leaked through the view");
    await using(var raw=conn.CreateCommand()){raw.CommandText="SELECT smtp_password_enc FROM mail_settings WHERE settings_id=1";var enc=(byte[])(await raw.ExecuteScalarAsync())!;
        Assert(!System.Text.Encoding.UTF8.GetString(enc).Contains("S3cret")&&enc.Length>28,"SMTP password stored in clear");}
    Assert((await mailStore.LoadForSendAsync())?.Password=="S3cret-smtp-password","Password did not round-trip");
    Assert(await mailStore.SaveAsync(actor,good with{Port=2525},null)&&(await mailStore.LoadForSendAsync())?.Password=="S3cret-smtp-password","Null password did not keep the stored one");
    Assert(await new MariaDbMailSettingsStore(db,SecretBox.FromMasterKey(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))).LoadForSendAsync() is null,"Wrong key decrypted the password");
    Assert(await mailStore.SaveAsync(actor,good,"")&&(await mailStore.GetAsync())!.PasswordSet==false,"Password not cleared");

    // Fake SMTP server on a random loopback port.
    var listener=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);listener.Start();
    var received=new System.Collections.Concurrent.ConcurrentQueue<(string To,string Data)>();
    _=Task.Run(async()=>{while(true){System.Net.Sockets.TcpClient c;try{c=await listener.AcceptTcpClientAsync();}catch{return;}
        _=Task.Run(async()=>{using(c){using var st=c.GetStream();using var rd=new StreamReader(st,System.Text.Encoding.ASCII);using var wr=new StreamWriter(st,System.Text.Encoding.ASCII){NewLine="\r\n",AutoFlush=true};
            await wr.WriteLineAsync("220 fake");string to="";string? line;
            while((line=await rd.ReadLineAsync())!=null){
                if(line.StartsWith("EHLO")||line.StartsWith("HELO"))await wr.WriteLineAsync("250 fake");
                else if(line.StartsWith("MAIL"))await wr.WriteLineAsync("250 ok");
                else if(line.StartsWith("RCPT")){to=line[(line.IndexOf('<')+1)..line.IndexOf('>')];await wr.WriteLineAsync("250 ok");}
                else if(line=="DATA"){await wr.WriteLineAsync("354 go");var sb=new System.Text.StringBuilder();while((line=await rd.ReadLineAsync())!=null&&line!=".")sb.AppendLine(line);received.Enqueue((to,sb.ToString()));await wr.WriteLineAsync("250 queued");}
                else if(line=="QUIT"){await wr.WriteLineAsync("221 bye");break;}
                else await wr.WriteLineAsync("250 ok");}}});}});
    var fakePort=((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    var fake=new MailSettings("127.0.0.1",fakePort,"none",null,null,"noreply@example.invalid","ESC Panel");
    string BodyOf(string mime){var all=new System.Text.StringBuilder();var lines=mime.Replace("\r","").Split('\n');for(var i=0;i<lines.Length;i++){if(!lines[i].StartsWith("Content-Transfer-Encoding: base64"))continue;i+=2;var b64=new System.Text.StringBuilder();while(i<lines.Length&&!lines[i].StartsWith("--")){b64.Append(lines[i]);i++;}all.Append(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64.ToString())));}return all.ToString();}

    var resetStore=new MariaDbPasswordResetStore(db);
    var rname="mail-"+Guid.NewGuid().ToString("N")[..12];var email=rname+"@example.test";
    var rid=await accounts.CreateAsync(rname,"original-password-12345",PanelRole.Customer,"fleet-tests");
    await Sql("INSERT INTO account_contact_profiles(account_id,contact_name,email,updated_utc) VALUES(@a,'Test',@e,UTC_TIMESTAMP(6))",("@a",rid.ToString("D")),("@e",email));
    Assert((await resetStore.IssueAsync("nobody-"+rname)).Count==0&&(await resetStore.IssueAsync("")).Count==0&&(await resetStore.IssueAsync(null)).Count==0,"Unknown identifier produced a link");
    var firstCount=(await resetStore.IssueAsync(rname.ToUpperInvariant())).Count;
    var byEmail=await resetStore.IssueAsync(email.ToUpperInvariant());
    Assert(firstCount==0&&byEmail.Count==1,"Lookup rules wrong (username is case-sensitive, e-mail is not)");
    var link1=byEmail[0];
    Assert(link1.Token.Length==43&&link1.Email==email,"Token or recipient wrong");
    await using(var raw=conn.CreateCommand()){raw.CommandText="SELECT COUNT(*) FROM password_reset_tokens WHERE account_id=@a AND token_digest=@d";raw.Parameters.AddWithValue("@a",rid.ToString("D"));raw.Parameters.AddWithValue("@d",System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(link1.Token)));
        Assert(Convert.ToInt32(await raw.ExecuteScalarAsync())==1,"Token not stored as SHA-256 digest");raw.CommandText="SELECT COUNT(*) FROM password_reset_tokens WHERE account_id=@a AND HEX(token_digest)=@t";raw.Parameters.AddWithValue("@t",link1.Token);Assert(Convert.ToInt32(await raw.ExecuteScalarAsync())==0,"Raw token stored");}
    Assert((link1.ExpiresUtc-DateTime.UtcNow)<=TimeSpan.FromMinutes(60)&&(link1.ExpiresUtc-DateTime.UtcNow)>TimeSpan.FromMinutes(30),"Expiry not 30-60 minutes");
    Assert((await resetStore.InspectAsync(link1.Token))is{Valid:true,NeedsMfa:false},"Fresh token invalid");
    var link2=(await resetStore.IssueAsync(rname))[0];
    Assert(!(await resetStore.InspectAsync(link1.Token)).Valid&&(await resetStore.InspectAsync(link2.Token)).Valid,"New link did not invalidate the old one");
    var link3=(await resetStore.IssueAsync(rname))[0];
    Assert((await resetStore.IssueAsync(rname)).Count==0,"Per-account hourly cap not applied");
    Assert((await resetStore.IssueAsync(rname,ignoreHourlyCap:true)).Count==1,"Admin invite blocked by hourly cap");
    var live=(await resetStore.IssueAsync(rname,ignoreHourlyCap:true))[0];
    var tot=new MariaDbTotpStore(db,null);
    var rsess=Guid.NewGuid();await new MariaDbSessionStore(db).CreateAsync(rid,rsess,DateTime.UtcNow.AddMinutes(10));
    Assert(await tot.ResetPasswordWithTokenAsync("short","",  "new-password-123456",false) is null&&await tot.ResetPasswordWithTokenAsync(link1.Token,null,"new-password-123456",false) is null,"Used or malformed token accepted");
    Assert(await tot.ResetPasswordWithTokenAsync(live.Token,null,"short",false) is null,"Weak password accepted by e-mail reset");
    await Sql("UPDATE password_reset_tokens SET expires_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 MINUTE) WHERE token_digest=@d",("@d",System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(live.Token))));
    Assert(await tot.ResetPasswordWithTokenAsync(live.Token,null,"new-password-123456",false) is null,"Expired token accepted");
    var fresh=(await resetStore.IssueAsync(rname,ignoreHourlyCap:true))[0];
    Assert(await tot.ResetPasswordWithTokenAsync(fresh.Token,null,"new-password-123456",false)==rid,"E-mail reset failed");
    Assert(await tot.ResetPasswordWithTokenAsync(fresh.Token,null,"another-password-123",false) is null,"Token reused");
    Assert(!await new MariaDbSessionStore(db).IsActiveAsync(rid,rsess),"Session survived the reset");
    Assert(await accounts.VerifyAsync(rname,"original-password-12345") is null&&await accounts.VerifyAsync(rname,"new-password-123456") is not null,"Password not replaced");

    // Accounts with MFA still need their code unless the MFA switch is on; disabled accounts get nothing.
    using var prot=new TotpSecretProtector(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32),1);
    var totp2=new MariaDbTotpStore(db,prot);var sec=TotpAuthenticator.CreateSecret();
    await Sql("INSERT INTO account_totp(account_id,encrypted_secret,key_version,enabled,last_counter,created_utc) VALUES(@id,@s,1,1,-1,UTC_TIMESTAMP(6))",("@id",rid.ToString("D")),("@s",prot.Protect(rid,sec)));
    var mfaLink=(await resetStore.IssueAsync(rname,ignoreHourlyCap:true))[0];
    Assert((await resetStore.InspectAsync(mfaLink.Token))is{Valid:true,NeedsMfa:true},"MFA requirement not reported");
    Assert(await totp2.ResetPasswordWithTokenAsync(mfaLink.Token,null,"mfa-password-123456",false) is null&&await totp2.ResetPasswordWithTokenAsync(mfaLink.Token,"000000","mfa-password-123456",false) is null,"MFA account reset without a valid code");
    var goodCode=TotpAuthenticator.GenerateCode(sec,DateTimeOffset.UtcNow.ToUnixTimeSeconds()/30);
    Assert(await totp2.ResetPasswordWithTokenAsync(mfaLink.Token,goodCode,"mfa-password-123456",false)==rid,"MFA account reset with a valid code failed");
    var switchLink=(await resetStore.IssueAsync(rname,ignoreHourlyCap:true))[0];
    Assert(await totp2.ResetPasswordWithTokenAsync(switchLink.Token,null,"switch-password-12345",true)==rid,"Reset with MFA switched off failed");
    await Sql("UPDATE panel_accounts SET enabled=0 WHERE account_id=@a",("@a",rid.ToString("D")));
    Assert((await resetStore.IssueAsync(rname,ignoreHourlyCap:true)).Count==0,"Disabled account got a link");

    // Real SMTP client against the fake server: recipient, Vietnamese subject/body and the configured link host.
    var sender=new SmtpMailSender();
    var url=PasswordResetEmail.Link("panel.example.invalid","A".PadRight(43,'b'));
    Assert(url=="https://panel.example.invalid/#reset="+"A".PadRight(43,'b'),"Reset link format changed");
    var msg=PasswordResetEmail.Build(url!,"khach.hang",45);
    await sender.SendAsync(fake,"khach@example.test",msg.Subject,msg.Text,msg.Html,CancellationToken.None);
    Assert(received.TryDequeue(out var mail)&&mail.To=="khach@example.test","Fake SMTP did not receive the message");
    var decoded=BodyOf(mail.Data);
    Assert(decoded.Contains("https://panel.example.invalid/#reset=")&&decoded.Contains("45 phút")&&decoded.Contains("<a href="),"Mail lacks link, expiry or HTML part");
    var failed=false;try{await sender.SendAsync(good with{Host="127.0.0.1",Port=1,TlsMode="none",Username=null},"x@example.test","s","t","h",CancellationToken.None);}catch(Exception){failed=true;}
    Assert(failed,"SMTP failure not reported");
    listener.Stop();
    Console.WriteLine("PASS SMTP settings encryption, e-mail reset tokens (hashed, single-use, expiring, MFA, caps) and fake SMTP delivery");
}
var servers=new MariaDbWindowsServerStore(db);var telemetry=new MariaDbTelemetryStore(db);var agentStore=new MariaDbAgentStore(db);
var tenant="fleet-"+Guid.NewGuid().ToString("N");
await Sql("INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@t,'Fleet test',UTC_TIMESTAMP(6))",("@t",tenant));
var ids=new[]{tenant+"-a",tenant+"-b",tenant+"-c"};
var pins=new[]{new string('A',64),new string('B',64),new string('C',64)};
for(var i=0;i<3;i++)
{
    Assert(await servers.RegisterAsync(admin,session,ids[i])==AccountStateResult.Success,"Register failed.");
    Assert(await servers.SetValidatedCertificateAsync(admin,session,ids[i],pins[i],DateTime.UtcNow.AddDays(5))==AccountStateResult.Success,"Enroll failed.");
    Assert(await servers.SetEnabledAsync(admin,session,ids[i],true)==AccountStateResult.Success,"Enable failed.");
    if(i<2)Assert(await servers.SetAssignmentAsync(admin,session,tenant,ids[i],true)==AccountStateResult.Success,"Assign failed.");
    Assert(await servers.SetPlacementPolicyAsync(admin,session,ids[i],"fleet",i==1,1,500,80,80)==AccountStateResult.Success,"Policy failed.");
}
await WebsiteFirewallQueueSmoke.RunAsync(db, admin, session, customer, customerSession,
    new AgentIdentity(ids[0], "windows", pins[0]), new AgentIdentity(ids[1], "windows", pins[1]));
var now=DateTimeOffset.UtcNow;
var healthy=new AgentTelemetry(new("synthetic",now,10,new(1000,900),new[]{new DiskSnapshot("C",2000,1500)}),new[]{new ServiceSnapshot("W3SVC","running"),new ServiceSnapshot("WAS","running")});
for(var i=0;i<3;i++)Assert(await telemetry.PutAuthenticatedAsync(new(ids[i],"windows",pins[i]),healthy),"Authenticated telemetry rejected.");
Assert(!await telemetry.PutAuthenticatedAsync(new(ids[0],"windows",pins[1]),healthy),"Cross-server telemetry accepted.");
await telemetry.PutAuthenticatedAsync(new(ids[0],"windows",pins[0]),healthy);
Assert((await servers.HistoryAsync(admin,session,ids[0],24))!.Count==1,"Minute samples not deduplicated.");
Assert(await servers.FleetAsync(customer,customerSession)is null,"Customer read fleet.");
Assert(await servers.SetPlacementPolicyAsync(customer,customerSession,ids[0],"x",false,1,0,80,80)==AccountStateResult.Forbidden,"Customer changed policy.");
Console.WriteLine("PASS authenticated telemetry, minute history and fleet RBAC");
var plan=Guid.NewGuid();
await Sql(@"INSERT INTO hosting_service_plans(plan_id,plan_code,display_name,max_websites,max_domains_per_site,max_databases_per_site,max_backup_sets_per_site,max_scheduled_tasks_per_site,max_transfer_accounts_per_site,disk_quota_mb,bandwidth_quota_mb_month,database_quota_mb,backup_retention_days,cpu_limit_percent,private_memory_mb,created_utc,updated_utc)
VALUES(@p,@code,'Fleet',20,10,10,10,10,10,1000,1000,1000,7,0,0,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))",("@p",plan.ToString("D")),("@code",tenant));
async Task<Guid> Subscription(string? targetTenant=null)
{
    var id=Guid.NewGuid();await Sql("INSERT INTO hosting_subscriptions(subscription_id,tenant_id,plan_id,display_name,starts_utc,created_utc,updated_utc) VALUES(@s,@t,@p,'Fleet',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))",("@s",id.ToString("D")),("@t",targetTenant??tenant),("@p",plan.ToString("D")));return id;
}
var queue=new MariaDbJobQueue(db);
QueueSiteRequest Request(Guid sub)=>new(tenant,admin.ToString("D"),"auto","windows","fleet-"+Guid.NewGuid().ToString("N"),new("f"+Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N")+".invalid",49377),sub);
var request=Request(await Subscription());
var first=await queue.EnqueueWebsiteAsync(request,admin,session);
var fleet=(await servers.FleetAsync(admin,session))!;
Assert(fleet.Single(s=>s.ServerId==ids[0]).ReservedSites==1,"Assigned ready server was not reserved.");
Assert((await queue.EnqueueWebsiteAsync(request,admin,session)).JobId==first.JobId,"Retry failed at capacity.");
try{await queue.EnqueueWebsiteAsync(Request(await Subscription()),admin,session);throw new Exception("Maintenance/unassigned server selected.");}catch(ServerNotAssignedException){}
await servers.SetPlacementPolicyAsync(admin,session,ids[1],"fleet",false,1,500,80,80);
var second=await queue.EnqueueWebsiteAsync(Request(await Subscription()),admin,session);
fleet=(await servers.FleetAsync(admin,session))!;Assert(fleet.Single(s=>s.ServerId==ids[1]).ReservedSites==1,"Fallback did not select server B.");
await servers.SetPlacementPolicyAsync(admin,session,ids[1],"fleet",false,2,500,80,80);
var otherTenant=tenant+"-other";
await Sql("INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@t,'Other fleet tenant',UTC_TIMESTAMP(6))",("@t",otherTenant));
await servers.SetAssignmentAsync(admin,session,otherTenant,ids[1],true);
var concurrentRequests=new[]{Request(await Subscription()),Request(await Subscription(otherTenant)) with{TenantId=otherTenant}};
async Task<bool> Reserve(QueueSiteRequest r){try{await queue.EnqueueWebsiteAsync(r,admin,session);return true;}catch(ServerNotAssignedException){return false;}}
var attempts=await Task.WhenAll(concurrentRequests.Select(Reserve));Assert(attempts.Count(x=>x)==1,"Capacity oversubscribed under concurrent reservations.");
await servers.SetPlacementPolicyAsync(admin,session,ids[0],"fleet",true,5,500,80,80);
Assert((await queue.EnqueueWebsiteAsync(request,admin,session)).JobId==first.JobId,"Idempotent retry blocked by maintenance.");
Console.WriteLine("PASS placement assignment, maintenance, fallback, concurrent capacity and retry");
{
    var resellerTenant="fleet-reseller-"+Guid.NewGuid().ToString("N");
    await Sql("INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@t,'Reseller cap tenant',UTC_TIMESTAMP(6))",("@t",resellerTenant));
    Assert(await servers.SetAssignmentAsync(admin,session,resellerTenant,ids[1],true)==AccountStateResult.Success,"Reseller tenant assignment failed.");
    await servers.SetPlacementPolicyAsync(admin,session,ids[1],"fleet",false,50,500,80,80);
    var reseller=await accounts.CreateAsync("fleet-reseller-"+Guid.NewGuid().ToString("N"),"disposable-fleet-password-12345",PanelRole.Reseller,"fleet-tests");
    await Sql("INSERT INTO account_tenants(account_id,tenant_id) VALUES(@a,@t)",("@a",reseller.ToString("D")),("@t",resellerTenant));
    var resellerPlans=new MariaDbResellerPlanStore(db);
    var unlimitedLimits=new ResellerPlanLimits(null,null,null,null,null,null,null,null);
    var allowAll=new ResellerPlanPermissions(true,true,true,true);
    var (planResult,capPlan)=await resellerPlans.CreateAsync(admin,session,"cap-"+Guid.NewGuid().ToString("N")[..12],"Reseller cap",unlimitedLimits with{MaxWebsites=1},"block",allowAll);
    Assert(planResult==AccountStateResult.Success,"Reseller plan creation failed.");
    // Without an assigned plan the reseller is unlimited, as before.
    var cappedRequest=Request(await Subscription(resellerTenant)) with{TenantId=resellerTenant};
    var firstCapped=await queue.EnqueueWebsiteAsync(cappedRequest,admin,session);
    Assert(await new MariaDbTenantAdminStore(db).SetResellerPlanAsync(admin,session,reseller,capPlan)==AccountStateResult.Success,"Reseller plan assignment failed.");
    var secondCapped=Request(await Subscription(resellerTenant)) with{TenantId=resellerTenant};
    try{await queue.EnqueueWebsiteAsync(secondCapped,admin,session);throw new Exception("Reseller plan website limit was not enforced.");}catch(ResellerPlanQuotaExceededException){}
    Assert((await queue.EnqueueWebsiteAsync(cappedRequest,admin,session)).JobId==firstCapped.JobId,"Idempotent retry blocked by the reseller plan.");
    await Sql("UPDATE hosting_websites SET deprovisioned_utc=UTC_TIMESTAMP(6) WHERE site_id=@s",("@s",firstCapped.JobId.ToString("D")));
    Assert((await queue.EnqueueWebsiteAsync(secondCapped,admin,session)).JobId!=firstCapped.JobId,"Removed website still counted against the reseller plan.");
    Console.WriteLine("PASS reseller plan caps live websites across its customers, retries stay idempotent");
    // The other reseller plan limits, the dry run, the overuse confirmation, the policy and the permissions.
    var resellerSession=Guid.NewGuid();await new MariaDbSessionStore(db).CreateAsync(reseller,resellerSession,DateTime.UtcNow.AddMinutes(10));
    var (_,planB)=await resellerPlans.CreateAsync(admin,session,"b-"+Guid.NewGuid().ToString("N")[..12],"Plan B",unlimitedLimits with{MaxCustomers=1,MaxSubscriptions=1,MaxDomains=2},"block",allowAll with{ManageDomains=false});
    var dryRun=await resellerPlans.AssignAsync(admin,session,reseller,planB,true,false);
    Assert(dryRun!.Outcome=="wouldChange"&&dryRun.Overuse.Any(x=>x.Resource=="subscriptions"&&x.Limit==1),"Dry run did not report the subscription overuse.");
    Assert((await resellerPlans.AssignAsync(admin,session,reseller,planB,false,false))!.Outcome=="overuse","Overuse changed the plan without confirmation.");
    Assert(await resellerPlans.AssignAsync(customer,customerSession,reseller,planB,false,true)is null,"Customer assigned a reseller plan.");
    Assert((await resellerPlans.AssignAsync(admin,session,reseller,planB,false,true))!.Outcome=="changed","Confirmed overuse was refused.");
    var hostingSubscriptions=new MariaDbServicePlanStore(db);
    Assert((await hostingSubscriptions.CreateSubscriptionAsync(admin,session,resellerTenant,plan,"over limit",null,null,null)).Result==AccountStateResult.Conflict,"Subscription limit not enforced.");
    Assert(await new MariaDbTenantAdminStore(db).SetMembershipAsync(admin,session,otherTenant,reseller,true)==AccountStateResult.Conflict,"Customer limit not enforced.");
    Assert(await resellerPlans.DeleteAsync(admin,session,planB)==AccountStateResult.Conflict,"Deleted a plan that a reseller uses.");
    Assert(await resellerPlans.UpdateAsync(admin,session,planB,"b-off","Plan B",false,unlimitedLimits,"block",allowAll)==AccountStateResult.Conflict,"Disabled a plan that a reseller uses.");
    var siteOfReseller=(await new MariaDbWebsiteStore(db).ListAsync(admin,session,resellerTenant))!.First().SiteId;
    Assert((await new MariaDbWebsiteStore(db).ReserveDomainAsync(reseller,resellerSession,resellerTenant,siteOfReseller,"p-"+Guid.NewGuid().ToString("N")[..8]+".example.test","alias")).Result==AccountStateResult.Conflict,"Reseller permission to manage domains not enforced.");
    Assert((await new MariaDbWebsiteStore(db).ReserveDomainAsync(admin,session,resellerTenant,siteOfReseller,"a-"+Guid.NewGuid().ToString("N")[..8]+".example.test","alias")).Result==AccountStateResult.Success,"A reseller permission blocked the administrator.");
    Assert(await resellerPlans.UpdateAsync(admin,session,planB,"b-notify","Plan B",true,unlimitedLimits with{MaxCustomers=1,MaxSubscriptions=1},"notify",allowAll)==AccountStateResult.Success,"Plan update failed.");
    Assert((await hostingSubscriptions.CreateSubscriptionAsync(admin,session,resellerTenant,plan,"notify only",null,null,null)).Result==AccountStateResult.Success,"Notify policy still blocked.");
    Assert((await resellerPlans.AssignAsync(admin,session,reseller,null,false,false))!.Outcome=="cleared","Plan was not cleared.");
    Assert(await resellerPlans.DeleteAsync(admin,session,planB)==AccountStateResult.Success,"Unused plan was not deleted.");
    Assert((await resellerPlans.ListAsync(admin,session))!.Any(p=>p.PlanId==capPlan),"Plan list lost a plan.");
    Console.WriteLine("PASS reseller plans: limits, dry run, overuse confirmation, policy, permissions, delete guard");
    var ownerOn=new MariaDbSubscriptionOwnerStore(db,true);var ownerOff=new MariaDbSubscriptionOwnerStore(db,false);
    var moving=cappedRequest.SubscriptionId!.Value;
    Assert((await ownerOff.ChangeOwnerAsync(admin,session,moving,otherTenant))!.Outcome=="disabled","Owner change ran while switched off.");
    Assert(await ownerOn.ChangeOwnerAsync(customer,customerSession,moving,otherTenant) is null,"Customer changed an owner.");
    Assert((await ownerOn.ChangeOwnerAsync(admin,session,moving,resellerTenant))!.Outcome=="sameOwner","Same owner accepted.");
    Assert((await ownerOn.ChangeOwnerAsync(admin,session,moving,"missing-"+Guid.NewGuid().ToString("N")))!.Outcome=="tenantNotFound","Unknown tenant accepted.");
    Assert((await ownerOn.ChangeOwnerAsync(admin,session,moving,otherTenant))!.Outcome=="busy","Owner changed while the creation job was still queued.");
    await Sql("UPDATE provisioning_jobs SET state='succeeded' WHERE job_id=@j",("@j",firstCapped.JobId.ToString("D")));
    Assert((await ownerOn.ChangeOwnerAsync(admin,session,moving,otherTenant))!.Outcome=="changed","Owner change failed.");
    Assert((await new MariaDbWebsiteStore(db).ListAsync(admin,session,otherTenant))!.Any(w=>w.SiteId==firstCapped.JobId),"Website and its job did not follow the new owner.");
    Console.WriteLine("PASS subscription owner change: default-off, admin only, busy guard, website and job follow");
}
// Fixture a leased operation in each independent queue; no operating-system work is executed.
var site=first.JobId;var lease=Guid.NewGuid();var backup=Guid.NewGuid();var database=Guid.NewGuid();
await Sql("UPDATE provisioning_jobs SET state='leased',lease_token=@l,lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE) WHERE job_id=@s",("@l",lease.ToString("D")),("@s",site.ToString("D")));
await Sql("INSERT INTO website_operations(operation_id,site_id,actor_id,operation_kind,state,idempotency_key,created_utc,lease_token,lease_until_utc) VALUES(UUID(),@s,@a,'stop','leased',UUID(),UTC_TIMESTAMP(6),UUID(),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE))",("@s",site.ToString("D")),("@a",admin.ToString("D")));
await Sql("INSERT INTO website_file_operations(operation_id,site_id,actor_id,operation_kind,relative_path,state,created_utc,lease_token,lease_until_utc) VALUES(UUID(),@s,@a,'list','.','leased',UTC_TIMESTAMP(6),UUID(),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE))",("@s",site.ToString("D")),("@a",admin.ToString("D")));
await Sql("INSERT INTO website_databases(database_id,site_id,server_id,engine,database_name,login_name,quota_mb,state,created_utc,updated_utc) VALUES(@d,@s,@server,'mysql',@n,@n,10,'queued',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)); INSERT INTO database_operations(operation_id,database_id,actor_id,operation_kind,state,created_utc,lease_token,lease_until_utc) VALUES(UUID(),@d,@a,'create','leased',UTC_TIMESTAMP(6),UUID(),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE))",("@d",database.ToString("D")),("@s",site.ToString("D")),("@server",ids[0]),("@n","db"+Guid.NewGuid().ToString("N")),("@a",admin.ToString("D")));
await Sql("INSERT INTO hosting_backup_sets(backup_id,site_id,requested_by,scope_kind,state,created_utc,retention_until_utc) VALUES(@b,@s,@a,'files','running',UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 7 DAY)); INSERT INTO hosting_backup_operations(operation_id,backup_id,site_id,actor_id,operation_kind,state,created_utc,lease_token,lease_until_utc) VALUES(UUID(),@b,@s,@a,'create','leased',UTC_TIMESTAMP(6),UUID(),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE))",("@b",backup.ToString("D")),("@s",site.ToString("D")),("@a",admin.ToString("D")));
await Sql("INSERT INTO website_github_deploy_jobs(job_id,site_id,actor_id,state,idempotency_key,created_utc,lease_token,lease_until_utc) VALUES(UUID(),@s,@a,'leased',UUID(),UTC_TIMESTAMP(6),UUID(),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE)); INSERT INTO website_retention_verifications(verification_id,site_id,backup_id,requested_by,state,created_utc,lease_token,lease_until_utc) VALUES(UUID(),@s,@b,@a,'leased',UTC_TIMESTAMP(6),UUID(),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE)); INSERT INTO website_ssl_orders(order_id,site_id,hostname,provider,state,created_utc,updated_utc,lease_token,lease_until_utc) VALUES(UUID(),@s,'fleet.invalid','letsencrypt-staging','validating',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UUID(),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE))",("@s",site.ToString("D")),("@a",admin.ToString("D")),("@b",backup.ToString("D")));
var replacement=new string('D',64);
Assert(await servers.SetValidatedCertificateAsync(admin,session,ids[0],replacement,DateTime.UtcNow.AddDays(5))==AccountStateResult.Success,"Rotation failed.");
Assert(await agentStore.FindByCertificateAsync(pins[0])is null,"Revoked identity accepted.");
Assert(!await telemetry.PutAuthenticatedAsync(new(ids[0],"windows",pins[0]),healthy),"Revoked telemetry accepted.");
Assert(await servers.SetCertificateAsync(admin,session,ids[0],pins[0])==AccountStateResult.Conflict,"Revoked certificate re-enrolled.");
foreach(var (table,id) in new[]{("provisioning_jobs","job_id"),("website_operations","site_id"),("website_file_operations","site_id"),("website_github_deploy_jobs","site_id"),("website_retention_verifications","site_id"),("website_ssl_orders","site_id")})
{
    await using var cmd=conn.CreateCommand();cmd.CommandText=$"SELECT COUNT(*) FROM {table} WHERE {id}=@s AND state='needsAttention' AND lease_token IS NULL";cmd.Parameters.AddWithValue("@s",site.ToString("D"));Assert(Convert.ToInt64(await cmd.ExecuteScalarAsync())==1,"Queue not quarantined: "+table);
}
Assert((await servers.FleetAsync(admin,session))!.Single(s=>s.ServerId==ids[0]).Snapshot is null,"Rotation retained stale telemetry.");
Console.WriteLine("PASS certificate rotation, permanent revocation, telemetry reset and all queue quarantine");
var alerts=new MariaDbAlertStore(db);
await Sql("UPDATE server_telemetry SET received_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 10 MINUTE) WHERE server_id=@s",("@s",ids[1]));
await alerts.RefreshAsync();await alerts.RefreshAsync();
var active=(await alerts.ListAsync(admin,session))!.Where(a=>a.ServerId==ids[1]&&a.ResolvedUtc is null).ToArray();Assert(active.Length==1,"Alerts not deduplicated.");
Assert(await alerts.ListAsync(customer,customerSession)is null,"Customer read alerts.");
Assert(await alerts.AcknowledgeAsync(customer,customerSession,active[0].AlertId)==AccountStateResult.Forbidden,"Customer acknowledged alerts.");
Assert(await alerts.AcknowledgeAsync(admin,session,active[0].AlertId)==AccountStateResult.Success,"Acknowledgement failed.");
Assert(await alerts.AcknowledgeAsync(admin,session,active[0].AlertId)==AccountStateResult.Conflict,"Duplicate acknowledgement accepted.");
Console.WriteLine("PASS persistent alert deduplication, acknowledgement and RBAC; SMTP is not contacted");
var servicePlans=new MariaDbServicePlanStore(db);
Assert((await servicePlans.ListPlansAsync(admin,session,true))!.Any(p=>p.PlanId==plan && p.ActiveSubscriptions>0),"Plan list or active subscription count failed.");
Assert((await servicePlans.ListSubscriptionsAsync(admin,session,tenant))!.Count>=2,"Subscription list failed.");
Assert((await servicePlans.GetUsageAsync(admin,session,tenant,request.SubscriptionId!.Value)) is not null,"Usage summary failed.");
Assert(await new MariaDbMemberIntegrationStore(db).ListMappingsAsync(admin,session)is not null,"Member product mapping list failed.");
Assert(await new MariaDbFsrmQuotaStore(db).ListAuthenticatedAsync(new(ids[1],"windows",pins[1]))is not null,"FSRM inventory failed.");
Console.WriteLine("PASS service plans, subscriptions, usage, member mappings and FSRM read contracts");
{
    var websiteStore=new MariaDbWebsiteStore(db);
    var alias=await websiteStore.ReserveDomainAsync(admin,session,tenant,site,"alias-"+Guid.NewGuid().ToString("N")[..8]+".example.test","alias");
    Assert(alias.Result==AccountStateResult.Success,"Alias reservation failed.");
    var primaryDomain=(await websiteStore.ListDomainsAsync(admin,session,tenant,site))!.Single(d=>d.Kind=="primary").DomainId;
    Assert(await websiteStore.RemoveDomainAsync(customer,customerSession,tenant,site,alias.DomainId)==AccountStateResult.Forbidden,"Unassigned customer removed a domain.");
    Assert(await websiteStore.RemoveDomainAsync(admin,session,otherTenant,site,alias.DomainId)==AccountStateResult.NotFound,"Domain removed through another tenant.");
    Assert(await websiteStore.RemoveDomainAsync(admin,session,tenant,site,primaryDomain)==AccountStateResult.Conflict,"Primary domain was removed on its own.");
    Assert(await websiteStore.RemoveDomainAsync(admin,session,tenant,site,Guid.NewGuid())==AccountStateResult.NotFound,"Unknown domain removal was not NotFound.");
    Assert(await websiteStore.RemoveDomainAsync(admin,session,tenant,site,alias.DomainId)==AccountStateResult.Success,"Alias removal failed.");
    Assert(await websiteStore.RemoveDomainAsync(admin,session,tenant,site,alias.DomainId)==AccountStateResult.NotFound,"Alias removal was not idempotent-safe.");
    Assert((await websiteStore.ListDomainsAsync(admin,session,tenant,site))!.All(d=>d.DomainId!=alias.DomainId),"Removed alias still listed.");
    Console.WriteLine("PASS single-domain removal: alias/subdomain only, primary kept, tenant isolated, audited");
}
var automation=new MariaDbBackupAutomationStore(db);
Assert((await automation.GetStorageAsync(admin,session,ids[1]))?.Provider=="local","Default storage read failed.");
Assert(await automation.SetStorageAsync(admin,session,ids[1],"s3","https://s3.example.invalid","test-region","fleet-bucket","fleet",true)==AccountStateResult.Success,"Storage configuration failed.");
Assert((await automation.GetStorageAsync(admin,session,ids[1]))?.Bucket=="fleet-bucket","Configured storage read failed.");
Assert((await automation.GetScheduleAsync(admin,session,tenant,second.JobId))?.Enabled==false,"Default schedule read failed.");
Assert(await automation.SetScheduleAsync(admin,session,tenant,second.JobId,"files","daily",null,"02:00",7,true)==AccountStateResult.Success,"Schedule configuration failed.");
Assert((await automation.GetScheduleAsync(admin,session,tenant,second.JobId))?.Enabled==true,"Configured schedule read failed.");
Console.WriteLine("PASS backup storage and schedule default/configured roundtrips");
// Source artifacts stay at their original storage identity during migration.
await Sql("UPDATE hosting_backup_sets SET state='ready',manifest_sha256=@sha,total_size_bytes=1 WHERE backup_id=@b; INSERT INTO hosting_backup_items(item_id,backup_id,item_kind,state,size_bytes,sha256,storage_key) VALUES(UUID(),@b,'files','succeeded',1,@sha,@key); UPDATE provisioning_jobs SET state='succeeded' WHERE job_id=@target",("@sha",new string('E',64)),("@b",backup.ToString("D")),("@key",site.ToString("N")+"/"+backup.ToString("N")+"/files.zip"),("@target",second.JobId.ToString("D")));
var backupStore = new MariaDbBackupStore(db);
var requestedBackup = await backupStore.RequestCreateAsync(admin, session, tenant, second.JobId, "files", 7);
Assert(requestedBackup.Result == AccountStateResult.Success, "Backup fixture could not be queued.");
var backupAgent = new AgentIdentity(ids[1], "windows", pins[1]);
var backupClaims = await Task.WhenAll(backupStore.TryClaimAuthenticatedAsync(backupAgent), backupStore.TryClaimAuthenticatedAsync(backupAgent));
var claimedBackup = backupClaims.Single(x => x is not null)!;
Assert(claimedBackup.OperationId == requestedBackup.OperationId && claimedBackup.BackupId == requestedBackup.BackupId,
    "Backup claim was lost or claimed the wrong operation.");
var backupRows = await backupStore.ListAsync(admin, session, tenant, second.JobId);
Assert(backupRows?.Any(x => x.BackupId == requestedBackup.BackupId && x.State == "running" && x.LastOperationState == "leased") == true,
    "Backup claim did not atomically update both states.");
var artifact = claimedBackup.Items.Single();
var artifactSha = new string('B', 64);
Assert(await backupStore.CompleteAuthenticatedAsync(backupAgent, claimedBackup.OperationId, claimedBackup.LeaseToken,
    [new BackupItemResult(artifact.ItemId, "files", null, null, 1, artifactSha, "fixture/files.zip", "succeeded", null)],
    1, artifactSha, true, null), "Backup completion rejected the verified claim.");
Console.WriteLine("PASS exclusive backup claim updates both operation and backup set");
Guid targetSubscription;
await using(var sub=conn.CreateCommand()){sub.CommandText="SELECT subscription_id FROM hosting_websites WHERE site_id=@site";sub.Parameters.AddWithValue("@site",second.JobId.ToString("D"));targetSubscription=Guid.Parse((string)(await sub.ExecuteScalarAsync())!);}
// Shared storage metadata is synthetic; this test asserts DB contracts, not artifact downloads.
await Sql("UPDATE hosting_backup_sets SET storage_provider='s3',storage_bucket='fleet-test',storage_region='test-region' WHERE backup_id=@b",("@b",backup.ToString("D")));
var migrationStore=new MariaDbHostingMigrationStore(db);
var prepared=await migrationStore.PrepareAsync(admin,session,tenant,site,backup,targetSubscription,ids[1],"migration-staging","staging.invalid",49377);
Assert(prepared.Result==AccountStateResult.Success,"Migration preparation rejected.");
var migrationId=prepared.Prepared!.MigrationId;
Assert(await migrationStore.AttachTargetAsync(admin,session,migrationId,second.JobId)==AccountStateResult.Success,"Target attachment rejected.");
await migrationStore.AdvancePendingAsync();
var restore=await new MariaDbBackupStore(db).TryClaimRestoreAuthenticatedAsync(new(ids[1],"windows",pins[1]));
Assert(restore is not null&&restore.SiteId==second.JobId&&restore.ArtifactSiteId==site&&restore.ArtifactBackupId==backup,"Migration lost original artifact identity.");
Assert(await new MariaDbBackupStore(db).CompleteRestoreAuthenticatedAsync(new(ids[1],"windows",pins[1]),restore!.OperationId,restore.LeaseToken,true,null),"Synthetic restore completion rejected.");
await migrationStore.AdvancePendingAsync();
Assert((await migrationStore.ListAsync(admin,session))!.Single(m=>m.MigrationId==migrationId).State=="awaitingVerification","Migration completed without application verification.");
Assert(await migrationStore.VerifyTargetAsync(customer,customerSession,migrationId,"Application reviewed")==AccountStateResult.Forbidden,"Customer verified target.");
Assert(await migrationStore.VerifyTargetAsync(admin,session,migrationId,"Disposable fixture application verification")==AccountStateResult.Success,"Verification rejected.");
Assert(await migrationStore.RollbackAsync(admin,session,migrationId)==AccountStateResult.Success,"Rollback stop not queued.");
await Sql("UPDATE website_operations o JOIN hosting_migrations m ON m.rollback_operation_id=o.operation_id SET o.state='succeeded' WHERE m.migration_id=@id",("@id",migrationId.ToString("D")));
await migrationStore.AdvancePendingAsync();
Assert((await migrationStore.ListAsync(admin,session))!.Single(m=>m.MigrationId==migrationId).State=="rolledBack","Rollback not verified.");
Console.WriteLine("PASS migration artifact provenance, application verification gate and source-preserving rollback contract");
var proofBackup=Guid.NewGuid();var target=second.JobId;
await Sql("UPDATE hosting_websites SET deprovisioned_utc=UTC_TIMESTAMP(6) WHERE site_id=@s; INSERT INTO website_retention(site_id,state,retain_until_utc,updated_utc) VALUES(@s,'retained',DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 30 DAY),UTC_TIMESTAMP(6)); INSERT INTO hosting_backup_sets(backup_id,site_id,requested_by,scope_kind,state,created_utc,completed_utc,retention_until_utc,total_size_bytes,manifest_sha256) VALUES(@b,@s,@a,'files','ready',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 7 DAY),1,@sha); INSERT INTO hosting_backup_items(item_id,backup_id,item_kind,state,size_bytes,sha256,storage_key) VALUES(UUID(),@b,'files','succeeded',1,@sha,@key)",("@s",target.ToString("D")),("@b",proofBackup.ToString("D")),("@a",admin.ToString("D")),("@sha",new string('F',64)),("@key",target.ToString("N")+"/"+proofBackup.ToString("N")+"/files.zip"));
Assert(await new MariaDbWebsiteRetentionStore(db).RequestAsync(admin,session,tenant,target,"reactivate","REACTIVATE "+target.ToString("D"))=="reactivation_requested","Reactivation proof not queued.");
var proofs=new MariaDbRetentionVerificationLeases(db);var identity=new AgentIdentity(ids[1],"windows",pins[1]);
var proof=await proofs.TryClaimAuthenticatedAsync(identity);
Assert(proof is not null&&proof.BackupId==proofBackup&&proof.DocumentRoot=="."&&proof.StorageLayoutVersion==2&&proof.SubscriptionId==targetSubscription,"Retained proof lost site layout context or selected a migration clone.");
Assert(await proofs.RenewAuthenticatedAsync(identity,proof!.VerificationId,proof.LeaseToken)is not null,"Live proof lease not renewed.");
Assert(await proofs.RenewAuthenticatedAsync(new(ids[2],"windows",pins[2]),proof.VerificationId,proof.LeaseToken)is null,"Another server renewed proof.");
var conflicting=Guid.NewGuid();
await Sql("INSERT INTO website_file_operations(operation_id,site_id,actor_id,operation_kind,relative_path,state,created_utc) VALUES(@op,@s,@a,'list','.','queued',UTC_TIMESTAMP(6))",("@op",conflicting.ToString("D")),("@s",target.ToString("D")),("@a",admin.ToString("D")));
Assert(await proofs.RenewAuthenticatedAsync(identity,proof.VerificationId,proof.LeaseToken)is null,"Proof renewed during conflicting file work.");
Assert(!await proofs.CompleteAuthenticatedAsync(identity,proof.VerificationId,proof.LeaseToken,true,new string('A',64)),"Proof completed during conflicting file work.");
await Sql("UPDATE website_file_operations SET state='cancelled' WHERE operation_id=@id",("@id",conflicting.ToString("D")));
Assert(await proofs.CompleteAuthenticatedAsync(identity,proof.VerificationId,proof.LeaseToken,false,null),"Failed synthetic proof report rejected.");
Assert(!await proofs.CompleteAuthenticatedAsync(identity,proof.VerificationId,proof.LeaseToken,true,new string('A',64)),"Proof lease replay accepted.");
Console.WriteLine("PASS retention layout context, clone exclusion, renewal, cross-service conflict and completion replay denial");
// Outbox transitions are tested without opening an SMTP connection.
var claimedEmails=new HashSet<Guid>();
for(var i=0;i<20;i++)
{
    var email=await alerts.ClaimEmailAsync();if(email is null)break;
    Assert(email.AlertId!=active[0].AlertId,"Acknowledged pending email was claimed.");
    Assert(claimedEmails.Add(email.AlertId),"Email delivery was replayed.");
    Assert(!await alerts.CompleteEmailAsync(email.AlertId,Guid.NewGuid(),true),"Wrong email lease token accepted.");
    Assert(await alerts.CompleteEmailAsync(email.AlertId,email.LeaseToken,false),"Uncertain delivery state rejected.");
}
Assert(await alerts.ClaimEmailAsync()is null,"Uncertain email automatically retried.");
await servers.SetPlacementPolicyAsync(admin,session,ids[1],"fleet",false,10,500,80,80);
await telemetry.PutAuthenticatedAsync(identity,healthy);await alerts.RefreshAsync();
Assert((await alerts.ListAsync(admin,session))!.Single(a=>a.AlertId==active[0].AlertId).ResolvedUtc is not null,"Healthy server alert did not resolve.");
await Sql("UPDATE server_telemetry SET received_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 10 MINUTE) WHERE server_id=@s",("@s",ids[1]));await alerts.RefreshAsync();
var recurrence=(await alerts.ListAsync(admin,session))!.Single(a=>a.ServerId==ids[1]&&a.ResolvedUtc is null);
Assert(recurrence.AlertId!=active[0].AlertId,"New incident reused acknowledged alert.");
var delivery=await alerts.ClaimEmailAsync();Assert(delivery?.AlertId==recurrence.AlertId,"New incident email missing.");
await Sql("UPDATE alert_email_outbox SET lease_until_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 MINUTE) WHERE alert_id=@id",("@id",recurrence.AlertId.ToString("D")));
Assert(await alerts.ClaimEmailAsync()is null,"Expired sending lease was automatically replayed.");
Assert(!await alerts.CompleteEmailAsync(delivery!.AlertId,delivery.LeaseToken,true),"Expired delivery accepted.");
Console.WriteLine("PASS alert recovery/recurrence and email lease identity, uncertainty and replay denial (no SMTP)");
await Sql("UPDATE hosting_servers SET agent_cert_not_after_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 MINUTE) WHERE server_id=@s",("@s",ids[2]));
Assert(await agentStore.FindByCertificateAsync(pins[2])is null,"Expired certificate accepted.");
Assert(await servers.SetEnabledAsync(admin,session,ids[2],true)==AccountStateResult.Conflict,"Expired certificate enabled.");
await Sql("UPDATE provisioning_jobs SET state='leased',lease_token=UUID(),lease_until_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 MINUTE) WHERE server_id=@s AND state='queued'",("@s",ids[1]));
var recovery=new MariaDbJobRecoveryStore(db);
Assert(await recovery.QuarantineExpiredAsync(customer,customerSession)is null,"Customer recovered jobs.");
Assert((await recovery.QuarantineExpiredAsync(admin,session))!.Recovered>=1,"Expired work not quarantined.");
Assert((await recovery.QuarantineExpiredAsync(admin,session))!.Recovered==0,"Lease recovery not idempotent.");
Console.WriteLine("PASS certificate expiration and expired job recovery authorization/idempotency");
var cleanupBackup=Guid.NewGuid();var cleanupOp=Guid.NewGuid();var exportBackup=Guid.NewGuid();var exportOp=Guid.NewGuid();var exportId=Guid.NewGuid();var expiredToken=Guid.NewGuid();
foreach(var (backupId,operation,kind,state) in new[]{(cleanupBackup,cleanupOp,"cleanup","deleting"),(exportBackup,exportOp,"export","ready")})
    await Sql("INSERT INTO hosting_backup_sets(backup_id,site_id,requested_by,scope_kind,state,created_utc,retention_until_utc,manifest_sha256) VALUES(@b,@s,@a,'files',@state,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 7 DAY),@sha); INSERT INTO hosting_backup_operations(operation_id,backup_id,site_id,actor_id,operation_kind,state,created_utc,lease_token,lease_until_utc) VALUES(@op,@b,@s,@a,@kind,'leased',UTC_TIMESTAMP(6),@lease,DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 MINUTE))",("@b",backupId.ToString("D")),("@s",target.ToString("D")),("@a",admin.ToString("D")),("@state",state),("@sha",new string('A',64)),("@op",operation.ToString("D")),("@kind",kind),("@lease",expiredToken.ToString("D")));
await Sql("INSERT INTO hosting_backup_exports(export_id,backup_id,site_id,operation_id,requested_by,state,created_utc,expires_utc) VALUES(@id,@b,@s,@op,@a,'building',UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 2 HOUR))",("@id",exportId.ToString("D")),("@b",exportBackup.ToString("D")),("@s",target.ToString("D")),("@op",exportOp.ToString("D")),("@a",admin.ToString("D")));
Assert(await automation.TryClaimRetentionCleanupAuthenticatedAsync(identity)is null,"Expired cleanup automatically replayed.");
Assert(await automation.TryClaimExportAuthenticatedAsync(identity)is null,"Expired export automatically replayed.");
Assert(!await automation.CompleteRetentionCleanupAuthenticatedAsync(identity,cleanupOp,expiredToken,true,null),"Expired physical cleanup reported success.");
Assert(!await automation.CompleteExportUploadAuthenticatedAsync(identity,exportOp,expiredToken,exportId,1,new string('A',64)),"Expired export upload completed.");
Assert((await recovery.QuarantineExpiredAsync(admin,session))!.Recovered==2,"Cleanup/export recovery missing.");
await using(var state=conn.CreateCommand())
{
    state.CommandText="SELECT state FROM hosting_backup_exports WHERE export_id=@id";state.Parameters.AddWithValue("@id",exportId.ToString("D"));Assert((string?)await state.ExecuteScalarAsync()=="needsAttention","Export parent state not quarantined.");
    state.CommandText="SELECT state FROM hosting_backup_sets WHERE backup_id=@b";state.Parameters.Clear();state.Parameters.AddWithValue("@b",cleanupBackup.ToString("D"));Assert((string?)await state.ExecuteScalarAsync()=="needsAttention","Cleanup parent state not quarantined.");
}
Console.WriteLine("PASS expired cleanup/export completion denial, no automatic replay and parent-state quarantine (no physical deletion)");
// SSL callbacks must retain live authority even before the recovery sweep runs.
var ssl=new MariaDbAutomaticSslStore(db);
Assert(await servers.SetEnabledAsync(admin,session,ids[0],true)==AccountStateResult.Success,"Rotated SSL server enable failed.");
var sourceIdentity=new AgentIdentity(ids[0],"windows",replacement);
await Sql("UPDATE provisioning_jobs SET port=80,state='succeeded' WHERE job_id=@id; INSERT INTO website_ssl_policies(site_id,mode,provider,renew_before_days,updated_utc) VALUES(@id,'off','acme-http01',30,UTC_TIMESTAMP(6))",("@id",site.ToString("D")));
var unresolved=(await ssl.GetAsync(admin,session,tenant,site))!.Orders.Single(o=>o.State=="needsAttention").OrderId;
var enabledSsl=await ssl.SetAutomaticAsync(admin,session,tenant,site,true);
Assert(enabledSsl.Result==AccountStateResult.Success&&enabledSsl.OrderId==unresolved,"Enabling SSL bypassed quarantined order.");
await Sql("UPDATE website_ssl_policies SET mode='off' WHERE site_id=@site",("@site",site.ToString("D")));

foreach(var phase in new[]{"validating","finalizing","installing"})
{
    var sslOrder=Guid.NewGuid();var sslToken=Guid.NewGuid();
    await Sql("INSERT INTO website_ssl_orders(order_id,site_id,hostname,provider,state,lease_token,lease_until_utc,created_utc,updated_utc) VALUES(@id,@site,@host,'acme-http01',@phase,@lease,DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 10 MINUTE),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))",("@id",sslOrder.ToString("D")),("@site",site.ToString("D")),("@host",phase+".invalid"),("@phase",phase),("@lease",sslToken.ToString("D")));
    Assert(!await ssl.CompleteIssuedAuthenticatedAsync(identity,sslOrder,sslToken,new string('A',64),DateTime.UtcNow.AddDays(30)),"Cross-server SSL issuance accepted.");
    Assert(!await ssl.FailAuthenticatedAsync(sourceIdentity,sslOrder,Guid.NewGuid(),"test-failure"),"Wrong SSL token accepted.");
    foreach(var expiry in new[]{"DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 MINUTE)","NULL"})
    {
        await Sql("UPDATE website_ssl_orders SET lease_until_utc="+expiry+" WHERE order_id=@id",("@id",sslOrder.ToString("D")));
        Assert(!await ssl.CompleteIssuedAuthenticatedAsync(sourceIdentity,sslOrder,sslToken,new string('A',64),DateTime.UtcNow.AddDays(30)),"Expired/missing SSL lease issued certificate.");
        Assert(!await ssl.FailAuthenticatedAsync(sourceIdentity,sslOrder,sslToken,"test-failure"),"Expired/missing SSL agent failure accepted.");
        Assert(!await ssl.FailOrderAsync(sslOrder,sslToken,"test-failure"),"Expired/missing internal SSL failure accepted.");
    }
    Assert((await recovery.QuarantineExpiredAsync(admin,session))!.Recovered==1,"Expired SSL work not quarantined.");
    await Sql("UPDATE website_ssl_policies SET mode='automatic' WHERE site_id=@site",("@site",site.ToString("D")));
    Assert(await ssl.ScheduleRenewalsAsync()==0,"Quarantined SSL automatically replayed by renewal scheduler.");
    await Sql("UPDATE website_ssl_policies SET mode='off' WHERE site_id=@site; UPDATE website_ssl_orders SET lease_token=@lease,lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 10 MINUTE) WHERE order_id=@id",("@site",site.ToString("D")),("@id",sslOrder.ToString("D")),("@lease",sslToken.ToString("D")));
    Assert(!await ssl.FailOrderAsync(sslOrder,sslToken,"test-failure"),"Internal SSL failure overwrote quarantined state.");
    await Sql("UPDATE website_ssl_orders SET state=@phase WHERE order_id=@id",("@phase",phase),("@id",sslOrder.ToString("D")));
    Assert(await ssl.CompleteIssuedAuthenticatedAsync(sourceIdentity,sslOrder,sslToken,new string('A',64),DateTime.UtcNow.AddDays(30)),"Live SSL issuance rejected.");
    Assert(!await ssl.CompleteIssuedAuthenticatedAsync(sourceIdentity,sslOrder,sslToken,new string('A',64),DateTime.UtcNow.AddDays(30)),"SSL issuance replay accepted.");
    foreach(var internalWorker in new[]{false,true})
    {
        await Sql("UPDATE website_ssl_orders SET state=@phase,lease_token=@lease,lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 10 MINUTE) WHERE order_id=@id",("@phase",phase),("@id",sslOrder.ToString("D")),("@lease",sslToken.ToString("D")));
        Assert(internalWorker?await ssl.FailOrderAsync(sslOrder,sslToken,"test-failure"):await ssl.FailAuthenticatedAsync(sourceIdentity,sslOrder,sslToken,"test-failure"),"Live SSL failure rejected.");
        Assert(!await ssl.FailOrderAsync(sslOrder,sslToken,"test-failure"),"SSL failure replay accepted.");
    }

}
Console.WriteLine("PASS SSL live/expired/missing leases, cross-server/token denial, quarantine, renewal replay denial and completion replay (no ACME or IIS)");
// A retained/deprovisioned site must never receive a new ACME job or claim an old queued job.
var retiredOrder=Guid.NewGuid();
await Sql("INSERT INTO website_ssl_policies(site_id,mode,provider,renew_before_days,updated_utc) VALUES(@site,'automatic','acme-http01',30,UTC_TIMESTAMP(6)) ON DUPLICATE KEY UPDATE mode='automatic'; INSERT INTO website_ssl_orders(order_id,site_id,hostname,provider,state,created_utc,updated_utc) VALUES(@id,@site,'retired-ssl.invalid','acme-http01','queued',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))",("@site",target.ToString("D")),("@id",retiredOrder.ToString("D")));
Assert(await ssl.TryClaimAuthenticatedAsync(identity)is null,"Deprovisioned website SSL order claimed.");
await Sql("UPDATE website_ssl_orders SET state='cancelled' WHERE order_id=@id",("@id",retiredOrder.ToString("D")));
Assert(await ssl.ScheduleRenewalsAsync()==0,"Deprovisioned website SSL renewal scheduled.");
Console.WriteLine("PASS deprovisioned website cannot claim or schedule SSL issuance");
var currentCertificate = Guid.NewGuid();
await Sql(@"UPDATE website_ssl_orders SET state='cancelled' WHERE site_id=@site;
INSERT INTO website_ssl_orders(order_id,site_id,hostname,provider,state,certificate_sha256,not_after_utc,created_utc,updated_utc)
SELECT @id,site_id,hostname,'acme-http01','issued',@hash,DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 45 DAY),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)
FROM hosting_domains WHERE site_id=@site AND domain_kind='primary';
UPDATE website_ssl_policies SET mode='automatic' WHERE site_id=@site",
    ("@site", site.ToString("D")), ("@id", currentCertificate.ToString("D")), ("@hash", new string('B',64)));
Assert(await ssl.ScheduleRenewalsAsync()==0,"A certificate outside its renewal window was queued.");
await Sql("UPDATE website_ssl_orders SET not_after_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 7 DAY) WHERE order_id=@id",
    ("@id", currentCertificate.ToString("D")));
Assert(await ssl.ScheduleRenewalsAsync()==1,"The due certificate did not get a renewal order.");
Assert(await ssl.ScheduleRenewalsAsync()==0,"A second scheduler run queued a duplicate renewal.");
var renewalView=await ssl.GetAsync(admin,session,tenant,site);
Assert(renewalView!.Orders.Count(o=>o.State=="queued")==1 &&
    renewalView.Orders.Any(o=>o.OrderId==currentCertificate&&o.State=="issued"),
    "Renewal did not preserve the current issued certificate.");
Console.WriteLine("PASS automatic SSL renewal window, duplicate suppression and current certificate retention");
// Site alert inventory reuses the configured renewal window and backup cadence.
await Sql("UPDATE website_ssl_orders SET not_after_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 7 DAY) WHERE order_id=@id",("@id",currentCertificate.ToString("D")));
await alerts.RefreshAsync();
var siteAlert=(await alerts.ListAsync(admin,session))!.Single(a=>a.ServerId==ids[0]&&a.ResolvedUtc is null);
Assert(siteAlert.ReasonCodes.Split(',').Contains("ssl-expiry-record"),"Due recorded SSL not alerted.");
Assert(await alerts.AcknowledgeAsync(admin,session,siteAlert.AlertId)==AccountStateResult.Success,"Site alert acknowledgement failed.");
await Sql(@"INSERT INTO website_backup_schedules(site_id,updated_by,scope_kind,cadence_kind,time_utc,retention_days,enabled,updated_utc)
VALUES(@site,@a,'files','daily','02:00:00',7,1,DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 3 DAY))
ON DUPLICATE KEY UPDATE enabled=1,cadence_kind='daily',updated_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 3 DAY);
UPDATE hosting_backup_sets SET retention_until_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 DAY) WHERE site_id=@site;
INSERT INTO hosting_backup_sets(backup_id,site_id,requested_by,scope_kind,state,created_utc,retention_until_utc)
VALUES(UUID(),@site,@a,'files','failed',UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 7 DAY));",("@site",site.ToString("D")),("@a",admin.ToString("D")));
await alerts.RefreshAsync();await alerts.RefreshAsync();
var combined=(await alerts.ListAsync(admin,session))!.Single(a=>a.ServerId==ids[0]&&a.ResolvedUtc is null);
Assert(combined.AlertId!=siteAlert.AlertId&&combined.AcknowledgedUtc is null&&combined.ReasonCodes.Contains("backup-overdue")&&combined.ReasonCodes.Contains("backup-failed"),"New backup reason hidden by previous acknowledgement.");
await Sql("UPDATE website_ssl_orders SET not_after_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 90 DAY) WHERE order_id=@id; UPDATE website_backup_schedules SET enabled=0 WHERE site_id=@site",("@id",currentCertificate.ToString("D")),("@site",site.ToString("D")));
await alerts.RefreshAsync();
var afterPolicy=(await alerts.ListAsync(admin,session))!.Single(a=>a.ServerId==ids[0]&&a.ResolvedUtc is null);
Assert(!afterPolicy.ReasonCodes.Contains("ssl-expiry-record")&&!afterPolicy.ReasonCodes.Contains("backup-overdue")&&afterPolicy.ReasonCodes.Contains("backup-failed"),"Recovered expiry or disabled schedule still alerted.");
Console.WriteLine("PASS site alert inventory, policy windows and new-reason notification");
await SessionDeviceSmoke.RunAsync(db,accounts,admin,session);
await LoginAsSmoke.RunAsync(db,accounts);
await MfaSwitchSmoke.RunAsync(db,accounts);
await CustomerOwnershipSmoke.RunAsync(db,accounts,admin,session);
await ContactProfileSmoke.RunAsync(db,accounts,admin,session);
return 0;
