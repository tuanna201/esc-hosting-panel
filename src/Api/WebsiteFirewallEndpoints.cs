using Esc.Panel.Core;
using Esc.Panel.Data;

internal static class WebsiteFirewallEndpoints
{
    internal static void Map(WebApplication app, MariaDbWebsiteFirewallStore store,
        Func<HttpContext, CancellationToken, Task<ValidatedSession?>> activeSession,
        Func<HttpContext, CancellationToken, Task<AgentIdentity?>> findAgent)
    {
        var admin = app.MapGroup("/api/v1/admin/servers/{serverId}/website-firewall");
        admin.MapGet("/", async (string serverId, HttpContext context, CancellationToken token) =>
        {
            var session = await activeSession(context, token);
            if (session is null) return Results.Unauthorized();
            var rules = await store.ListAsync(session.AccountId, session.SessionId, serverId, token);
            return rules is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(rules);
        });
        admin.MapPut("/{ruleId:guid}", async (string serverId, Guid ruleId, Change request,
            HttpContext context, CancellationToken token) =>
        {
            var session = await activeSession(context, token);
            if (session is null) return Results.Unauthorized();
            try
            {
                var local = WebsiteFirewallAddress.Local(request.LocalAddress);
                var result = await store.QueueAsync(session.AccountId, session.SessionId, serverId, ruleId,
                    local, request.RemoteAddress, request.Action,
                    app.Configuration[$"ESC_PANEL_FIREWALL_SITE_IPS:{serverId}"], token);
                return result switch
                {
                    AccountStateResult.Success => Results.Accepted(),
                    AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                    AccountStateResult.NotFound => Results.NotFound(),
                    _ => Results.Conflict()
                };
            }
            catch (ArgumentException) { return Results.BadRequest(); }
        });

        var agent = app.MapGroup("/agent/v1/website-firewall");
        agent.MapPost("/claim", async (HttpContext context, CancellationToken token) =>
        {
            var identity = await findAgent(context, token);
            if (identity is null) return Results.Unauthorized();
            var lease = await store.ClaimAsync(identity, token);
            return lease is null ? Results.NoContent() : Results.Ok(lease);
        });
        agent.MapPost("/{ruleId:guid}/complete", async (Guid ruleId, Completion request,
            HttpContext context, CancellationToken token) =>
        {
            var identity = await findAgent(context, token);
            if (identity is null) return Results.Unauthorized();
            if (request.OperationId == Guid.Empty || request.LeaseToken == Guid.Empty || request.Success is null)
                return Results.BadRequest();
            return await store.CompleteAsync(identity, ruleId, request.OperationId, request.LeaseToken,
                request.Success.Value, token) ? Results.NoContent() : Results.Conflict();
        });
    }

    internal sealed record Change(string? LocalAddress, string? RemoteAddress, string? Action);
    internal sealed record Completion(Guid OperationId, Guid LeaseToken, bool? Success);
}
