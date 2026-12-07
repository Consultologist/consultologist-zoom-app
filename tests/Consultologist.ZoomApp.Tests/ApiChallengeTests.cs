using Consultologist.ZoomApp.Security;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;

using Microsoft.Extensions.DependencyInjection;

using Xunit;

namespace Consultologist.ZoomApp.Tests;

/// <summary>
/// The panel calls /api/* with fetch. A sign-in redirect to Microsoft is
/// cross-origin, so fetch fails with "Failed to fetch" and the panel never learns
/// it must sign in. /api/* answers 401 instead (app.js then navigates to the
/// sign-in); every other path keeps the redirect.
/// </summary>
public class ApiChallengeTests
{
    [Theory]
    [InlineData("/api/meeting/context")]
    [InlineData("/api/meeting/abc/consults")]
    [InlineData("/api/jobs/1")]
    public async Task AnApiCall_Gets401_AndIsNotRedirected(string path)
    {
        var (context, nextCalled) = Redirect(path);

        await context.Run();

        Assert.Equal(StatusCodes.Status401Unauthorized, context.Context.Response.StatusCode);
        Assert.True(context.Context.Handled);
        Assert.Equal("not-signed-in", context.Context.Response.Headers[ApiChallenge.ReasonHeader].ToString());
        Assert.False(nextCalled());
    }

    [Theory]
    [InlineData("/zoom/connect")]
    [InlineData("/zoom/callback")]
    [InlineData("/")]
    [InlineData("/apiary")]
    [InlineData("/signin")]
    public async Task APageLoad_KeepsTheSignInRedirect(string path)
    {
        var (context, nextCalled) = Redirect(path);

        await context.Run();

        Assert.True(nextCalled());
        Assert.NotEqual(StatusCodes.Status401Unauthorized, context.Context.Response.StatusCode);
        Assert.False(context.Context.Handled);
    }

    [Fact]
    public async Task TheAppsOpenIdConnectOptions_AnswerApiWith401()
    {
        // The wiring, not just the rule: Identity.Web installs its own handler, and
        // ours must wrap it in the options the app actually uses.
        await using var factory = new ZoomAppFactory();
        var options = factory.Services
            .GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<OpenIdConnectOptions>>()
            .Get(OpenIdConnectDefaults.AuthenticationScheme);
        var http = new DefaultHttpContext();
        http.Request.Path = "/api/meeting/context";
        var scheme = new AuthenticationScheme(OpenIdConnectDefaults.AuthenticationScheme, null, typeof(OpenIdConnectHandler));
        var redirect = new RedirectContext(http, scheme, options, new AuthenticationProperties());

        await options.Events.RedirectToIdentityProvider(redirect);

        Assert.Equal(StatusCodes.Status401Unauthorized, http.Response.StatusCode);
        Assert.True(redirect.Handled);
    }

    private static (Harness, Func<bool>) Redirect(string path)
    {
        var http = new DefaultHttpContext();
        http.Request.Path = path;
        var scheme = new AuthenticationScheme(OpenIdConnectDefaults.AuthenticationScheme, null, typeof(OpenIdConnectHandler));
        var redirect = new RedirectContext(http, scheme, new OpenIdConnectOptions(), new AuthenticationProperties());
        var called = false;
        var handler = ApiChallenge.AnswerApiWith401(_ => { called = true; return Task.CompletedTask; });
        return (new Harness(redirect, handler), () => called);
    }

    private sealed record Harness(RedirectContext Context, Func<RedirectContext, Task> Handler)
    {
        public Task Run() => Handler(Context);
    }
}
