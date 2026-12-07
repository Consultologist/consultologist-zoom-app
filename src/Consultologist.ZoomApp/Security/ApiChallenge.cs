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

    /// <summary>Why an /api call was refused, for the panel to show: one of
    /// <see cref="NotSignedIn"/>, <see cref="DifferentZoomUser"/>, <see cref="SignInAgain"/>,
    /// <see cref="PanelSignInEnded"/>.
    /// No personal detail, only which check failed.</summary>
    public const string ReasonHeader = "X-Consultologist-Reason";

    public const string NotSignedIn = "not-signed-in";
    public const string DifferentZoomUser = "different-zoom-user";
    public const string SignInAgain = "sign-in-again";
    public const string PanelSignInEnded = "panel-sign-in-ended";

    /// <summary>Answers 401 with the reason.</summary>
    public static void Refuse(HttpResponse response, string reason)
    {
        response.StatusCode = StatusCodes.Status401Unauthorized;
        response.Headers[ReasonHeader] = reason;
    }

    /// <summary>Wraps the existing OnRedirectToIdentityProvider handler.</summary>
    public static Func<RedirectContext, Task> AnswerApiWith401(Func<RedirectContext, Task> next) =>
        context =>
        {
            if (context.Request.Path.StartsWithSegments(ApiPrefix))
            {
                Refuse(context.Response, NotSignedIn);
                context.HandleResponse();
                return Task.CompletedTask;
            }
            return next(context);
        };
}
