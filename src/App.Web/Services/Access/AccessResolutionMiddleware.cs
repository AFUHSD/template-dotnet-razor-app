using System.Security.Claims;
using App.Web.Services.Events;

namespace App.Web.Services.Access;

/// <summary>
/// Runs between authentication and authorization, so policies see the roles the source of truth grants
/// today rather than anything decided at sign-in.
///
/// A person with no roles stays signed in (the platform cookie is shared, and signing it out here would sign
/// them out of every app) but fails the fallback policy, which sends them to the Denied page.
/// </summary>
public sealed partial class AccessResolutionMiddleware(RequestDelegate next, ILogger<AccessResolutionMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context, IAccessResolver resolver, IEventLog events, SessionStarts sessions)
    {
        if (context.User.Identity?.IsAuthenticated != true)
        {
            await next(context);
            return;
        }

        var roles = await resolver.ResolveRolesAsync(context.User, context.RequestAborted);

        // Identity claims only from the cookie; roles only from the resolver.
        var identity = new ClaimsIdentity(
            context.User.Claims.Where(c => c.Type != ClaimTypes.Role),
            context.User.Identity.AuthenticationType,
            ClaimTypes.Name,
            ClaimTypes.Role);
        foreach (var role in roles)
            identity.AddClaim(new Claim(ClaimTypes.Role, role));
        context.User = new ClaimsPrincipal(identity);

        if (roles.Count == 0)
        {
            var email = context.User.FindFirstValue(ClaimTypes.Email) ?? "(no email claim)";
            LogDenied(logger, email, context.Request.Path.Value);
            await events.SafeWriteAsync(
                new AppEvent("access-denied", "Denied", email, new { path = context.Request.Path.Value }),
                logger, context.RequestAborted);
        }
        else if (roles.Contains(AppRoles.User))
        {
            // The role the fallback policy requires, not "any role": a person holding only some other role is
            // still turned away, and a person who is turned away has not used the app.
            await RecordSessionStartAsync(context, events, sessions);
        }

        await next(context);
    }

    /// <summary>
    /// Usage: one event for a permitted person's first request of the day. Always the person who signed in;
    /// if the app ever lets one person view as another, the borrowed identity never gets one. A store that is
    /// down must not fail the page, so a failure is logged and tried again later.
    /// </summary>
    private async Task RecordSessionStartAsync(HttpContext context, IEventLog events, SessionStarts sessions)
    {
        var email = context.User.FindFirstValue(ClaimTypes.Email);
        if (string.IsNullOrWhiteSpace(email) || !sessions.ShouldRecord(email, out var day)) return;

        // This person first, then anyone held while the store was down. The first failure stops the run and
        // hands everyone not yet written back, so a store that is still down is asked once.
        var toWrite = new List<(string Identity, DateOnly Day)> { (email, day) };
        for (var i = 0; i < toWrite.Count; i++)
        {
            try
            {
                await events.WriteAsync(new AppEvent(SessionStarts.Action, "Success", toWrite[i].Identity), context.RequestAborted);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // The browser went away. Nothing is wrong with the store: no pause, just not counted as done.
                // A sink that reports its OWN timeout this way has not been cancelled by the request, and takes
                // the failure path below like any other store problem.
                for (var j = i; j < toWrite.Count; j++) sessions.NotWritten(toWrite[j].Identity, toWrite[j].Day);
                return;
            }
#pragma warning disable CA1031 // Deliberate: an event-store failure must not fail the request; it is logged and retried.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                for (var j = i; j < toWrite.Count; j++) sessions.WriteFailed(toWrite[j].Identity, toWrite[j].Day);
                LogSessionStartFailed(logger, ex);
                return;
            }

            sessions.Written(toWrite[i].Identity);
            if (i == 0) toWrite.AddRange(sessions.TakeDeferred());
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The session-start event could not be written; it will be tried again later")]
    private static partial void LogSessionStartFailed(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "Access denied for {Email} on {Path}")]
    private static partial void LogDenied(ILogger logger, string email, string? path);
}
