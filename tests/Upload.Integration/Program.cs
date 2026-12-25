using Esc.Panel.Core;
using Esc.Panel.Data;
using MySqlConnector;

// Chunked upload state machine against a disposable MariaDB: session limits, resume, finish, agent claim/renew/stream gating, cleanup.
var db = Environment.GetEnvironmentVariable("ESC_PANEL_TEST_DATABASE") ?? throw new Exception("Disposable database required.");
var options = new MySqlConnectionStringBuilder(db);
if (options.Server != "127.0.0.1" || options.Port != 23316 || options.Database != "esc_panel_test" || Environment.GetEnvironmentVariable("ESC_PANEL_DISPOSABLE_DB") != "1")
    throw new Exception("Upload integration requires disposable localhost:23316/esc_panel_test.");
await new MariaDbMigrationRunner(db).ApplyAsync("db/migrations");
await using var conn = MariaDbConnections.Create(db);
await conn.OpenAsync();
async Task Sql(string sql, params (string Key, object Value)[] args)
{
    await using var cmd = conn.CreateCommand(); cmd.CommandText = sql;
    foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value);
    await cmd.ExecuteNonQueryAsync();
}
async Task<T?> Scalar<T>(string sql, params (string Key, object Value)[] args)
{
    await using var cmd = conn.CreateCommand(); cmd.CommandText = sql;
    foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value);
    var scalar = await cmd.ExecuteScalarAsync();
    return scalar is null or DBNull ? default : (T)Convert.ChangeType(scalar, typeof(T));
}
void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
async Task Rejects(Func<Task> action, string message)
{
    try { await action(); } catch (ArgumentException) { return; }
    throw new Exception(message);
}

var accounts = new MariaDbAccountStore(db);
var sessions = new MariaDbSessionStore(db);
async Task<(Guid Account, Guid Session)> Admin()
{
    var account = await accounts.CreateAsync("upload-admin-" + Guid.NewGuid().ToString("N"), "disposable-upload-password-12345", PanelRole.Admin, "upload-tests");
    var session = Guid.NewGuid();
    Assert(await sessions.CreateAsync(account, session, DateTime.UtcNow.AddMinutes(10)), "Session creation failed.");
    return (account, session);
}
var (admin, adminSession) = await Admin();
var (other, otherSession) = await Admin();
var me = new UploadActor(admin, adminSession);
var stranger = new UploadActor(other, otherSession);

var tenant = "upload-" + Guid.NewGuid().ToString("N")[..12];
var serverId = "upload-srv-" + Guid.NewGuid().ToString("N")[..8];
var pin = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
var strangerServer = "upload-other-" + Guid.NewGuid().ToString("N")[..8];
var strangerPin = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
var site = Guid.NewGuid(); var job = Guid.NewGuid();
await Sql("INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@t,'Upload tenant',UTC_TIMESTAMP(6))", ("@t", tenant));
foreach (var (id, certificate) in new[] { (serverId, pin), (strangerServer, strangerPin) })
    await Sql("INSERT INTO hosting_servers(server_id,platform,enabled,agent_cert_sha256) VALUES(@s,'windows',1,@pin)", ("@s", id), ("@pin", certificate));
await Sql("INSERT INTO tenant_servers(tenant_id,server_id) VALUES(@t,@s)", ("@t", tenant), ("@s", serverId));
await Sql("INSERT INTO provisioning_jobs(job_id,tenant_id,actor_id,server_id,platform,schema_version,idempotency_key,request_hash,site_name,hostname,port,state,created_utc) VALUES(@j,@t,@a,@s,'windows',1,@k,@h,'upload-site','upload.invalid',8080,'succeeded',UTC_TIMESTAMP(6))",
    ("@j", job.ToString("D")), ("@t", tenant), ("@a", admin.ToString("D")), ("@s", serverId), ("@k", Guid.NewGuid().ToString("N")), ("@h", new string('a', 64)));
await Sql("INSERT INTO hosting_websites(site_id,tenant_id,server_id,site_name,create_job_id,created_utc) VALUES(@w,@t,@s,'upload-site',@j,UTC_TIMESTAMP(6))", ("@w", site.ToString("D")), ("@t", tenant), ("@s", serverId), ("@j", job.ToString("D")));
await Sql("INSERT INTO website_hosting_settings(site_id,updated_utc) VALUES(@w,UTC_TIMESTAMP(6))", ("@w", site.ToString("D")));

var store = new MariaDbSiteServicesStore(db);
var leases = new MariaDbFileOperationLeases(db);
var agent = new AgentIdentity(serverId, "windows", pin);
const long Cap = 20L * 1024 * 1024 * 1024;
const long Size = 9_000_001; // three 4 MiB chunks, the last one short
var hash = new string('A', 64);

// Validation: size, traversal, reserved Windows names.
foreach (var size in new long[] { 0, -5, FileOperationLimits.UploadBytes + 1 })
    await Rejects(() => store.CreateUploadAsync(admin, adminSession, tenant, site, "big.bin", size, Cap), "Invalid size accepted: " + size);
foreach (var path in new[] { "../x.bin", "a/../x.bin", ".", "con", "dir/NUL.txt", "a\\b", "/abs" })
    await Rejects(() => store.CreateUploadAsync(admin, adminSession, tenant, site, path, Size, Cap), "Unsafe path accepted: " + path);
Console.WriteLine("PASS upload session rejects bad sizes and unsafe paths");

var created = await store.CreateUploadAsync(admin, adminSession, tenant, site, "media/big.bin", Size, Cap);
Assert(created.Result == AccountStateResult.Success && created.Session is { ChunkCount: 3, State: "uploading" }, "Upload session not created.");
var upload = created.Session!;
Assert((await store.CreateUploadAsync(other, otherSession, "wrong-" + tenant, site, "x.bin", 10, Cap)).Result != AccountStateResult.Success, "Foreign tenant created an upload.");
Assert((await store.GetUploadAsync(stranger, tenant, site, upload.UploadId)).Session is null, "Another account can read the upload.");
Assert(await store.RecordUploadChunkAsync(stranger, tenant, site, upload.UploadId, 0, hash) != AccountStateResult.Success, "Another account stored a chunk.");
Assert((await store.BeginUploadChunkAsync(me, tenant, site, upload.UploadId, 0)).Session is not null, "Owner cannot begin a chunk.");
await Rejects(() => store.BeginUploadChunkAsync(me, tenant, site, upload.UploadId, 3), "Chunk past the end accepted.");
await Rejects(() => store.BeginUploadChunkAsync(me, tenant, site, upload.UploadId, -1), "Negative chunk accepted.");
await Rejects(() => store.RecordUploadChunkAsync(me, tenant, site, upload.UploadId, 0, "short"), "Bad chunk checksum accepted.");
Console.WriteLine("PASS upload session is scoped to its owner, tenant and chunk range");

// Ticket: lets this one upload outlive the 10 minute sign-in session, but only for the right upload and a non-revoked sign-in.
Assert(upload.Ticket is { Length: >= 32 }, "No upload ticket issued.");
Assert(await store.ResolveUploadTicketAsync(tenant, site, upload.UploadId, upload.Ticket) is { SessionMayHaveExpired: true } ticketActor && ticketActor.AccountId == admin, "Valid ticket rejected.");
Assert(await store.ResolveUploadTicketAsync(tenant, site, upload.UploadId, upload.Ticket + "x") is null, "Altered ticket accepted.");
Assert(await store.ResolveUploadTicketAsync(tenant, site, Guid.NewGuid(), upload.Ticket) is null, "Ticket accepted for another upload.");
Assert(await store.ResolveUploadTicketAsync(tenant, Guid.NewGuid(), upload.UploadId, upload.Ticket) is null, "Ticket accepted for another site.");
Assert(await store.ResolveUploadTicketAsync(tenant, site, upload.UploadId, "short") is null, "Short ticket accepted.");
Assert(await Scalar<string>("SELECT ticket_sha256 FROM website_file_uploads WHERE upload_id=@u", ("@u", upload.UploadId.ToString("D"))) != upload.Ticket, "Ticket stored in clear text.");
await Sql("UPDATE panel_sessions SET expires_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 MINUTE) WHERE session_id=@s", ("@s", adminSession.ToString("D")));
Assert((await store.GetUploadAsync(me, tenant, site, upload.UploadId)).Session is null, "Expired session still works without a ticket.");
var lapsed = await store.ResolveUploadTicketAsync(tenant, site, upload.UploadId, upload.Ticket);
Assert(lapsed is not null && (await store.GetUploadAsync(lapsed, tenant, site, upload.UploadId)).Session is not null, "Ticket cannot carry an upload past session expiry.");
Assert((await store.CreateUploadAsync(admin, adminSession, tenant, site, "late.bin", 10, Cap)).Result != AccountStateResult.Success, "New upload started with an expired session.");
await Sql("UPDATE panel_sessions SET revoked_utc=UTC_TIMESTAMP(6) WHERE session_id=@s", ("@s", adminSession.ToString("D")));
Assert(await store.ResolveUploadTicketAsync(tenant, site, upload.UploadId, upload.Ticket) is null, "Ticket survived sign-out.");
Assert((await store.GetUploadAsync(lapsed!, tenant, site, upload.UploadId)).Session is null, "Revoked session still authorized.");
await Sql("UPDATE panel_sessions SET revoked_utc=NULL WHERE session_id=@s", ("@s", adminSession.ToString("D")));
Console.WriteLine("PASS upload ticket survives session expiry but not sign-out, another upload or tampering");

// Limits per site and for staged bytes.
await Sql("UPDATE panel_sessions SET expires_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 10 MINUTE) WHERE session_id=@s", ("@s", adminSession.ToString("D")));
var extra = new List<Guid>();
for (var i = 0; i < 2; i++) extra.Add((await store.CreateUploadAsync(admin, adminSession, tenant, site, $"extra{i}.bin", 10, Cap)).Session!.UploadId);
Assert((await store.CreateUploadAsync(admin, adminSession, tenant, site, "fourth.bin", 10, Cap)).Result == AccountStateResult.Conflict, "More than three active uploads per site accepted.");
foreach (var id in extra) Assert(await store.AbortUploadAsync(me, tenant, site, id) == AccountStateResult.Success, "Abort failed.");
Assert((await store.CreateUploadAsync(admin, adminSession, tenant, site, "cap.bin", 1000, Size)).Result == AccountStateResult.Conflict, "Staging byte cap not enforced.");
Console.WriteLine("PASS per-site session limit and staging byte cap");

// Resume and finish.
Assert(await store.FinishUploadAsync(me, tenant, site, upload.UploadId, hash) .ContinueWith(t => t.Result.Result) == AccountStateResult.Conflict, "Finished with no chunks.");
Assert(await store.RecordUploadChunkAsync(me, tenant, site, upload.UploadId, 2, hash) == AccountStateResult.Success, "Chunk 2 not stored.");
Assert(await store.RecordUploadChunkAsync(me, tenant, site, upload.UploadId, 0, hash) == AccountStateResult.Success, "Chunk 0 not stored.");
Assert(await store.RecordUploadChunkAsync(me, tenant, site, upload.UploadId, 0, hash) == AccountStateResult.Success, "Chunk retry not idempotent.");
var resumed = (await store.GetUploadAsync(me, tenant, site, upload.UploadId)).Session!;
Assert(resumed.ReceivedChunks.SequenceEqual(new[] { 0, 2 }), "Resume does not list received chunks.");
Assert((await store.FinishUploadAsync(me, tenant, site, upload.UploadId, hash)).Result == AccountStateResult.Conflict, "Finished with a missing chunk.");
Assert(await store.RecordUploadChunkAsync(me, tenant, site, upload.UploadId, 1, hash) == AccountStateResult.Success, "Chunk 1 not stored.");
var finished = await store.FinishUploadAsync(me, tenant, site, upload.UploadId, hash);
Assert(finished.Result == AccountStateResult.Success && finished.OperationId != Guid.Empty, "Finish failed.");
Assert((await store.FinishUploadAsync(me, tenant, site, upload.UploadId, hash)).OperationId == finished.OperationId, "Finish is not idempotent.");
Assert(await store.RecordUploadChunkAsync(me, tenant, site, upload.UploadId, 1, hash) == AccountStateResult.Conflict, "Chunk accepted after finish.");
Assert(await store.AbortUploadAsync(me, tenant, site, upload.UploadId) == AccountStateResult.Conflict, "Queued upload aborted.");
Assert(await Scalar<long>("SELECT COUNT(*) FROM website_file_operations WHERE operation_id=@o AND operation_kind='upload' AND content_payload IS NULL AND upload_id=@u AND state='queued'",
    ("@o", finished.OperationId.ToString("D")), ("@u", upload.UploadId.ToString("D"))) == 1, "Queued upload row is wrong.");
Console.WriteLine("PASS resumable chunks, completeness check and idempotent finish");

// Agent side: an old agent must not see staged work; the new one gets size and proof; others cannot stream it.
Assert(await leases.TryClaimAuthenticatedAsync(agent, default, extended: true, stagedUploads: false) is null, "Agent without staged support claimed a staged upload.");
Assert(await leases.TryClaimAuthenticatedAsync(new(strangerServer, "windows", strangerPin), default, extended: true, stagedUploads: true) is null, "Another server claimed the upload.");
var lease = await leases.TryClaimAuthenticatedAsync(agent, default, extended: true, stagedUploads: true);
Assert(lease is { Kind: "upload", UploadSizeBytes: Size } && lease.UploadId == upload.UploadId && lease.UploadSha256 == hash && lease.ContentPayload is null && lease.RelativePath == "media/big.bin", "Staged upload lease is wrong.");
Assert(await leases.TryClaimAuthenticatedAsync(agent, default, extended: true, stagedUploads: true) is null, "Upload claimed twice.");
Assert(await leases.FindLeasedUploadAuthenticatedAsync(agent, lease!.OperationId, lease.LeaseToken) is { SizeBytes: Size } found && found.UploadId == upload.UploadId, "Lease holder cannot find its upload.");
Assert(await leases.FindLeasedUploadAuthenticatedAsync(agent, lease.OperationId, Guid.NewGuid()) is null, "Wrong lease token can stream the upload.");
Assert(await leases.FindLeasedUploadAuthenticatedAsync(new(strangerServer, "windows", strangerPin), lease.OperationId, lease.LeaseToken) is null, "Another server can stream the upload.");
Assert(await leases.RenewAuthenticatedAsync(agent, lease.OperationId, Guid.NewGuid()) is null, "Renewed with a wrong token.");
await Sql("UPDATE website_file_operations SET lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 10 SECOND) WHERE operation_id=@o", ("@o", lease.OperationId.ToString("D")));
var renewed = await leases.RenewAuthenticatedAsync(agent, lease.OperationId, lease.LeaseToken);
Assert(renewed is DateTime until && until > DateTime.UtcNow.AddSeconds(90), "Lease was not extended.");
Console.WriteLine("PASS staged upload is invisible to old agents, bound to its lease and renewable");

// Completion releases the staged bytes' bookkeeping.
Assert((await store.ListReleasableUploadsAsync(50)).Count == 0 || !(await store.ListReleasableUploadsAsync(50)).Contains(upload.UploadId), "Leased upload offered for cleanup.");
Assert(await leases.CompleteAuthenticatedAsync(agent, lease.OperationId, lease.LeaseToken, true, null, null), "Completion failed.");
Assert(await leases.FindLeasedUploadAuthenticatedAsync(agent, lease.OperationId, lease.LeaseToken) is null, "Upload still streamable after completion.");
Assert((await store.ListReleasableUploadsAsync(50)).Contains(upload.UploadId), "Finished upload not releasable.");

// Abandoned and aborted sessions are also releasable; forgetting removes chunk rows through the cascade.
var abandoned = (await store.CreateUploadAsync(admin, adminSession, tenant, site, "old.bin", 10, Cap)).Session!;
await Sql("UPDATE website_file_uploads SET expires_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 MINUTE) WHERE upload_id=@u", ("@u", abandoned.UploadId.ToString("D")));
Assert(await store.RecordUploadChunkAsync(me, tenant, site, abandoned.UploadId, 0, hash) == AccountStateResult.Conflict, "Expired session accepted a chunk.");
var aborted = (await store.CreateUploadAsync(admin, adminSession, tenant, site, "gone.bin", 10, Cap)).Session!;
Assert(await store.AbortUploadAsync(me, tenant, site, aborted.UploadId) == AccountStateResult.Success, "Abort failed.");
var releasable = await store.ListReleasableUploadsAsync(50);
Assert(releasable.Contains(abandoned.UploadId) && releasable.Contains(aborted.UploadId) && releasable.Contains(upload.UploadId), "Cleanup candidates are incomplete.");
await store.ForgetUploadsAsync(releasable);
Assert(await Scalar<long>("SELECT COUNT(*) FROM website_file_uploads WHERE site_id=@s", ("@s", site.ToString("D"))) == 0, "Upload rows survived cleanup.");
Assert(await Scalar<long>("SELECT COUNT(*) FROM website_file_upload_chunks WHERE upload_id=@u", ("@u", upload.UploadId.ToString("D"))) == 0, "Chunk rows survived cleanup.");
Console.WriteLine("PASS completion, abandonment and abort release staged uploads");

// Small inline uploads keep working exactly as before.
var inline = await store.QueueFileOperationAsync(admin, adminSession, tenant, site, "upload", "small.txt", null, Convert.ToBase64String("hello"u8.ToArray()));
Assert(inline.Result == AccountStateResult.Success, "Inline upload no longer queues.");
var inlineLease = await leases.TryClaimAuthenticatedAsync(agent, default, extended: true, stagedUploads: true);
Assert(inlineLease is { Kind: "upload", UploadId: null } && inlineLease.ContentPayload!.SequenceEqual("hello"u8.ToArray()), "Inline upload lease changed.");
Console.WriteLine("PASS inline uploads up to 1 MiB are unchanged");
