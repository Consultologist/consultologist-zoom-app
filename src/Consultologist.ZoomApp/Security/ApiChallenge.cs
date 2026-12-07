using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;

namespace Consultologist.ZoomApp.Security;

/// <summary>
/// How an unauthenticated request is challenged. The panel calls /api/* with
/// fetch; a redirect to Microsoft sign-in is cross-origin, so fetch fails with
/// "Failed to fetch" and the panel never learns it must sign in. Those calls get
/// 401 instead, and app.js navigates the panel to the sign-in page. Every other
/// path (a page load, /zoom/connect, /zoom/callback) keeps the redirect.
/// </summary>
public static class ApiChallenge
{
    public static readonly PathString ApiPrefix = "/api";

    /// <summary>Wraps the existing OnRedirectToIdentityProvider handler.</summary>
    public static Func<RedirectContext, Task> AnswerApiWith401(Func<RedirectContext, Task> next) =>
        context =>
        {
            if (context.Request.Path.StartsWithSegments(ApiPrefix))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.HandleResponse();
                return Task.CompletedTask;
            }
            return next(context);
        };
}
