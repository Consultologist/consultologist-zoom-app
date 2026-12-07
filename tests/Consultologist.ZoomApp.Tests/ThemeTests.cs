using System.Net;
using System.Text.RegularExpressions;

using Consultologist.ZoomApp.Core.Security;
using Consultologist.ZoomApp.Zoom;

using Microsoft.AspNetCore.Mvc.Testing;

using Xunit;

namespace Consultologist.ZoomApp.Tests;

/// <summary>
/// One stylesheet for the panel and the app's browser pages, following the
/// viewer's light or dark setting, and no inline styles, so the CSP's style-src
/// is 'self' alone. The panel opens on the sign-in and shows the meeting only once
/// signed in (#21).
/// </summary>
public class ThemeTests
{
    [Fact]
    public async Task TheStylesheet_FollowsLightAndDark()
    {
        await using var factory = new ZoomAppFactory();
        var css = await factory.CreateClient().GetStringAsync("/app.css");

        Assert.Contains("color-scheme: light dark", css);
        Assert.Contains("@media (prefers-color-scheme: dark)", css);
        Assert.Contains("--bg:", css);
    }

    [Fact]
    public async Task ThePanel_LinksTheStylesheet_AndHasNoInlineStyles()
    {
        await using var factory = new ZoomAppFactory();
        var html = await factory.CreateClient().GetStringAsync("/");

        Assert.Contains("<link rel=\"stylesheet\" href=\"/app.css\"", html);
        NoInlineStyles(html);
    }

    [Fact]
    public async Task ThePanel_OpensOnTheSignIn_WithTheMeetingViewHidden()
    {
        await using var factory = new ZoomAppFactory();
        var html = await factory.CreateClient().GetStringAsync("/");

        Assert.Matches("<section id=\"signed-out\" hidden>", html);
        Assert.Matches("<section id=\"signed-in\" hidden>", html);
        // Generate and the consults live only in the signed-in view.
        var signedIn = html[html.IndexOf("id=\"signed-in\"", StringComparison.Ordinal)..];
        Assert.Contains("id=\"generate\"", signedIn);
        Assert.Contains("id=\"consults\"", signedIn);
        var signedOut = html[html.IndexOf("id=\"signed-out\"", StringComparison.Ordinal)..html.IndexOf("id=\"signed-in\"", StringComparison.Ordinal)];
        Assert.DoesNotContain("id=\"generate\"", signedOut);
    }

    [Fact]
    public void TheCsp_AllowsNoInlineStyles()
    {
        var csp = CspPolicy.Build(new CspOptions());

        Assert.Contains("style-src 'self';", csp + ";");
        Assert.DoesNotContain("unsafe-inline", csp);
    }

    [Fact]
    public async Task TheConnectRefusalPage_UsesTheStylesheet()
    {
        await using var factory = new ZoomAppFactory { ZoomUserEmail = "someone.else@clinic.example" };
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await client.GetAsync("/zoom/callback?code=abc");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("<link rel=\"stylesheet\" href=\"/app.css\"", html);
        NoInlineStyles(html);
    }

    [Fact]
    public async Task ThePanelSigninFallbackPage_UsesTheStylesheet()
    {
        await using var factory = new ZoomAppFactory { DeepLinkFails = true };
        await factory.Tokens.StoreAsync(
            "clinician-1",
            new ZoomTokenSet("zoom-access", "zoom-refresh", DateTimeOffset.UtcNow.AddHours(1)),
            new ZoomTokenGrant(Core.Zoom.ZoomAccountGate.PersonalAccountsTenant, Core.Zoom.ZoomAccountGate.ByPersonalAccount));
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var html = await (await client.GetAsync("/zoom/panel-signin")).Content.ReadAsStringAsync();

        Assert.Contains("<link rel=\"stylesheet\" href=\"/app.css\"", html);
        NoInlineStyles(html);
    }

    private static void NoInlineStyles(string html)
    {
        Assert.DoesNotContain("<style", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(new Regex("\\sstyle\\s*=", RegexOptions.IgnoreCase), html);
    }
}
