using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;

using Consultologist.ZoomApp.Panel;
using Consultologist.ZoomApp.Zoom;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

using NSubstitute;

using Xunit;

namespace Consultologist.ZoomApp.Tests;

/// <summary>
/// Signing the Zoom panel in. Microsoft's sign-in page refuses to be framed, so the
/// panel can't sign in itself: the clinician signs in in their normal browser
/// (/zoom/panel-signin), which records "this Zoom user is this clinician" and sends
/// them back to Zoom through a deep link. When Zoom reopens the panel, its
/// encrypted X-Zoom-App-Context names the Zoom user, and the app signs the panel in
/// as the linked clinician (#12).
/// </summary>
public class PanelSigninTests
{
    private const string ClientSecret = "test-zoom-client-secret";
    private const string AuthCookie = ".AspNetCore.Cookies";

    [Fact]
    public async Task PanelSignin_WhenConnected_RecordsTheLink_AndReturnsToZoomByDeepLink()
    {
        await using var factory = new ZoomAppFactory();
        await Connect(factory);

        var response = await NoRedirects(factory).GetAsync("/zoom/panel-signin");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("zoommtg://zoom.us/test-deeplink", response.Headers.Location?.OriginalString);
        var link = await factory.PanelSignins.FindAsync("zoom-user-1");
        Assert.Equal("clinician-1", link?.ClinicianId);
    }

    [Fact]
    public async Task PanelSignin_WhenTheDeepLinkFails_RecordsTheLink_AndSaysReopenTheApp()
    {
        await using var factory = new ZoomAppFactory { DeepLinkFails = true };
        await Connect(factory);

        var response = await NoRedirects(factory).GetAsync("/zoom/panel-signin");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("open Consultologist again", await response.Content.ReadAsStringAsync());
        Assert.NotNull(await factory.PanelSignins.FindAsync("zoom-user-1"));
    }

    [Fact]
    public async Task PanelSignin_WhenTheZoomAccountGainedAnotherWayIn_IsRefused_AndRecordsNoLink()
    {
        // Connected while it signed in only with Microsoft; a Zoom password added since.
        await using var factory = new ZoomAppFactory { ZoomLoginTypes = new[] { 27, 100 } };
        await Connect(factory);

        var response = await NoRedirects(factory).GetAsync("/zoom/panel-signin");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("remove the other sign-in methods", await response.Content.ReadAsStringAsync());
        Assert.Null(await factory.PanelSignins.FindAsync("zoom-user-1"));
    }

    [Fact]
    public async Task PanelSignin_WhenNotConnected_ConnectsZoomFirst_AndComesBack()
    {
        await using var factory = new ZoomAppFactory();
        var client = NoRedirects(factory);

        var first = await client.GetAsync("/zoom/panel-signin");
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Equal("/zoom/connect", first.Headers.Location?.OriginalString);
        Assert.Contains(first.Headers.GetValues("Set-Cookie"), c => c.StartsWith("zoom_return=panel", StringComparison.Ordinal));

        // The connection is allowed (a personal account, Microsoft Zoom, same email):
        // the callback returns to the panel sign-in rather than the home page.
        var callback = new HttpRequestMessage(HttpMethod.Get, "/zoom/callback?code=abc");
        callback.Headers.Add("Cookie", "zoom_return=panel");
        var back = await client.SendAsync(callback);
        Assert.Equal("/zoom/panel-signin", back.Headers.Location?.OriginalString);
        Assert.Contains(back.Headers.GetValues("Set-Cookie"), c => c.StartsWith("zoom_return=;", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Callback_WhenAllowed_RecordsTheLink_SoTheNextPanelOpenSignsInSilently()
    {
        await using var factory = new ZoomAppFactory();

        var response = await NoRedirects(factory).GetAsync("/zoom/callback?code=abc");

        Assert.Equal("/", response.Headers.Location?.OriginalString);
        Assert.Equal("clinician-1", (await factory.PanelSignins.FindAsync("zoom-user-1"))?.ClinicianId);
    }

    [Fact]
    public async Task Callback_WhenRefused_RecordsNoLink()
    {
        await using var factory = new ZoomAppFactory { ZoomUserEmail = "someone.else@clinic.example" };

        await NoRedirects(factory).GetAsync("/zoom/callback?code=abc");

        Assert.Null(await factory.PanelSignins.FindAsync("zoom-user-1"));
    }

    [Fact]
    public async Task PanelSignin_WhenTheEngineTokenIsGone_SignsTheBrowserInAgainFirst()
    {
        // The in-memory token cache is lost on a restart (#16): a cookie alone can't
        // call the engine, so the browser takes a fresh Microsoft sign-in and comes back.
        await using var factory = new ZoomAppFactory { EngineTokenMissing = true };
        await Connect(factory);

        var response = await NoRedirects(factory).GetAsync("/zoom/panel-signin");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/signin?then=panel", response.Headers.Location?.OriginalString);
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith(AuthCookie + "=;", StringComparison.Ordinal));
        Assert.Null(await factory.PanelSignins.FindAsync("zoom-user-1"));
    }

    [Theory]
    [InlineData("panel", "/zoom/panel-signin")]
    [InlineData(null, "/")]
    [InlineData("https://evil.example/", "/")]
    public async Task SignIn_ReturnsOnlyToKnownPlaces(string? then, string expected)
    {
        await using var factory = new ZoomAppFactory();

        var response = await NoRedirects(factory).GetAsync(then is null ? "/signin" : $"/signin?then={Uri.EscapeDataString(then)}");

        Assert.Equal(expected, response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Home_ForALinkedZoomUser_SignsThePanelIn()
    {
        await using var factory = new ZoomAppFactory();
        await Connect(factory);
        await NoRedirects(factory).GetAsync("/zoom/panel-signin");

        var response = await HomeAs(factory, "zoom-user-1");

        Assert.True(SignsIn(response));
    }

    [Fact]
    public async Task Home_WithinTheLifetime_SignsIn_UntilThirtySixHoursAfterTheBrowserSignin()
    {
        // The cookie expires 36 hours after the browser sign-in that made the link,
        // not after this open: every open re-signs in, so a sliding lifetime would never end.
        await using var factory = new ZoomAppFactory();
        await Connect(factory);
        var linkedAt = DateTimeOffset.UtcNow.AddHours(-30);
        await factory.PanelSignins.SetAsync("zoom-user-1", LinkFor("clinician-1", linkedAt));

        var response = await HomeAs(factory, "zoom-user-1");

        Assert.True(SignsIn(response));
        var html = await response.Content.ReadAsStringAsync();
        var token = System.Text.RegularExpressions.Regex.Match(html, "<meta name=\"consultologist-panel\" content=\"([^\"]+)\"").Groups[1].Value;
        var payload = factory.Services.GetRequiredService<PanelTokens>().Read(token, DateTimeOffset.UtcNow);
        Assert.InRange(payload!.ExpiresAtUtc, linkedAt.Add(PanelSignin.Lifetime).AddMinutes(-1), linkedAt.Add(PanelSignin.Lifetime).AddMinutes(1));
    }

    [Fact]
    public async Task Home_AfterThirtySixHours_SignsOut_SoTheBrowserSignsInAgain()
    {
        await using var factory = new ZoomAppFactory();
        await Connect(factory);
        await factory.PanelSignins.SetAsync("zoom-user-1", LinkFor("clinician-1", DateTimeOffset.UtcNow.AddHours(-37)));

        var response = await HomeAs(factory, "zoom-user-1");

        Assert.False(SignsIn(response));
        Assert.Contains(Cookies(response), c => c.StartsWith(AuthCookie + "=;", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PanelSignin_StartsANewThirtySixHours()
    {
        await using var factory = new ZoomAppFactory();
        await Connect(factory);
        await factory.PanelSignins.SetAsync("zoom-user-1", LinkFor("clinician-1", DateTimeOffset.UtcNow.AddHours(-37)));

        await NoRedirects(factory).GetAsync("/zoom/panel-signin");

        var link = await factory.PanelSignins.FindAsync("zoom-user-1");
        Assert.InRange(link!.LinkedAtUtc, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
    }

    [Fact]
    public async Task Home_ChecksWithMicrosoftAtEveryOpen_BypassingTheCachedToken()
    {
        // A disabled account, revoked sessions or a reset password take effect at the
        // next open, not when the cached engine token runs out (up to an hour).
        await using var factory = new ZoomAppFactory();
        await Connect(factory);
        await NoRedirects(factory).GetAsync("/zoom/panel-signin");
        var tokens = factory.Services.GetRequiredService<Microsoft.Identity.Web.ITokenAcquisition>();
        tokens.ClearReceivedCalls();

        var response = await HomeAs(factory, "zoom-user-1");

        Assert.True(SignsIn(response));
        await tokens.Received(1).GetAccessTokenForUserAsync(
            Arg.Is<IEnumerable<string>>(s => s.Contains("api://engine/access_as_user")),
            Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Is<System.Security.Claims.ClaimsPrincipal?>(u => u != null && u.FindFirst(PanelSignin.ZoomUserClaim)!.Value == "zoom-user-1"),
            Arg.Is<Microsoft.Identity.Web.TokenAcquisitionOptions?>(o => o != null && o.ForceRefresh));
    }

    [Fact]
    public async Task Home_WhenMicrosoftRefuses_SignsThePanelOut()
    {
        await using var factory = new ZoomAppFactory();
        await Connect(factory);
        await NoRedirects(factory).GetAsync("/zoom/panel-signin");
        factory.EngineTokenMissing = true; // e.g. the account was disabled since

        var response = await HomeAs(factory, "zoom-user-1");

        Assert.False(SignsIn(response));
        Assert.Contains(Cookies(response), c => c.StartsWith(AuthCookie + "=;", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ThePanelsCookies_ArePartitioned_SoZoomsEmbeddedBrowserKeepsThem()
    {
        // The panel is embedded in Zoom's page, so to it the app's cookies are
        // third-party; Chromium keeps those only when Partitioned (CHIPS) (#20).
        await using var factory = new ZoomAppFactory();
        await Connect(factory);
        await NoRedirects(factory).GetAsync("/zoom/panel-signin");

        var response = await HomeAs(factory, "zoom-user-1");

        // The panel's sign-in now travels in the page (#25); the meeting cookie stays
        // partitioned for a browser that keeps it.
        var context = Cookies(response).Single(c => c.StartsWith(ZoomContextCookie.CookieName + "=", StringComparison.Ordinal));
        foreach (var cookie in new[] { context })
        {
            Assert.Contains("partitioned", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=none", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task SigningThePanelOut_DeletesThePartitionedCookie()
    {
        // A partitioned cookie is deleted only by a deletion that is partitioned too.
        await using var factory = new ZoomAppFactory();

        var response = await HomeAs(factory, "zoom-user-9");

        var deletion = Cookies(response).Single(c => c.StartsWith(AuthCookie + "=;", StringComparison.Ordinal));
        Assert.Contains("partitioned", deletion, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An401_SaysWhy_WhenThePanelSigninIsForAnotherZoomUser()
    {
        await using var factory = new ZoomAppFactory { PanelZoomUser = "zoom-user-1" };
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost/") });
        var open = new HttpRequestMessage(HttpMethod.Get, "/");
        open.Headers.Add("X-Zoom-App-Context", MakeContext("zoom-user-2"));
        await client.SendAsync(open);

        var response = await client.GetAsync("/api/meeting/context");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("different-zoom-user", response.Headers.GetValues(Consultologist.ZoomApp.Security.ApiChallenge.ReasonHeader).Single());
    }

    [Fact]
    public async Task An401_SaysWhy_WhenTheEngineTokenIsGone()
    {
        await using var factory = new ZoomAppFactory { EngineTokenMissing = true };

        var response = await factory.CreateClient().GetAsync("/api/jobs/job-1");

        Assert.Equal("sign-in-again", response.Headers.GetValues(Consultologist.ZoomApp.Security.ApiChallenge.ReasonHeader).Single());
    }

    [Fact]
    public async Task ThePanel_ShowsTheReasonForA401()
    {
        await using var factory = new ZoomAppFactory();
        var app = await factory.CreateClient().GetStringAsync("/app.js");

        Assert.Contains("X-Consultologist-Reason", app);
    }

    [Fact]
    public async Task Home_ForAnUnlinkedZoomUser_DoesNotSignIn()
    {
        await using var factory = new ZoomAppFactory();
        await Connect(factory);
        await NoRedirects(factory).GetAsync("/zoom/panel-signin");

        var response = await HomeAs(factory, "zoom-user-2");

        Assert.False(SignsIn(response));
    }

    [Fact]
    public async Task Home_AfterTheConnectionIsWithdrawn_DoesNotSignIn_AndForgetsTheLink()
    {
        await using var factory = new ZoomAppFactory();
        await Connect(factory);
        await NoRedirects(factory).GetAsync("/zoom/panel-signin");
        await factory.Tokens.DeleteGrantedAsync("personal", Core.Zoom.ZoomAccountGate.PersonalAccountsTenant);

        var response = await HomeAs(factory, "zoom-user-1");

        Assert.False(SignsIn(response));
        Assert.Null(await factory.PanelSignins.FindAsync("zoom-user-1"));
    }

    [Fact]
    public async Task Home_ForAnUnlinkedZoomUser_SignsOutAnEarlierPanelSignin()
    {
        // The Zoom client switches from John's Zoom account to Jane's on the same
        // device: Jane's open must not keep John's sign-in cookie.
        await using var factory = new ZoomAppFactory();
        await Connect(factory);
        await NoRedirects(factory).GetAsync("/zoom/panel-signin");

        var response = await HomeAs(factory, "zoom-user-2");

        Assert.Contains(Cookies(response), c => c.StartsWith(AuthCookie + "=;", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ThePanelSignin_CarriesTheZoomUserItWasMadeFor()
    {
        var signin = new PanelSignin("clinician-1", new[] { new PanelClaim("name", "Dr Smith") }, DateTimeOffset.UtcNow);

        var principal = signin.ToPrincipal("zoom-user-1");

        Assert.Equal("zoom-user-1", principal.FindFirst(PanelSignin.ZoomUserClaim)?.Value);
    }

    [Theory]
    [InlineData("zoom-user-1", HttpStatusCode.OK)]
    [InlineData("zoom-user-2", HttpStatusCode.Unauthorized)]
    public async Task AnApiCall_FromThePanel_IsBoundToTheZoomUserOfThisOpen(string openedBy, HttpStatusCode expected)
    {
        await using var factory = new ZoomAppFactory { PanelZoomUser = "zoom-user-1" };
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost/") });
        var open = new HttpRequestMessage(HttpMethod.Get, "/");
        open.Headers.Add("X-Zoom-App-Context", MakeContext(openedBy));
        await client.SendAsync(open); // sets the verified context cookie for this open

        var response = await client.GetAsync("/api/meeting/context");

        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData("zoom-user-1", "zoom-user-1", false)]
    [InlineData("zoom-user-1", "zoom-user-2", true)]
    [InlineData("zoom-user-1", null, true)]
    [InlineData(null, "zoom-user-2", false)]
    public void AnApiCall_IsRefused_WhenThePanelSigninIsForAnotherZoomUser(string? signedInAs, string? openedBy, bool refused)
    {
        // A panel sign-in (it carries a Zoom user) is honoured only for that Zoom
        // user's open; a browser sign-in (no Zoom user claim) is unaffected.
        var claims = new List<System.Security.Claims.Claim> { new("name", "Dr Smith") };
        if (signedInAs is not null)
        {
            claims.Add(new System.Security.Claims.Claim(PanelSignin.ZoomUserClaim, signedInAs));
        }

        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(claims, "Cookies"));

        Assert.Equal(refused, PanelSignin.IsForAnotherZoomUser(user, openedBy));
    }

    [Fact]
    public async Task AnApiCall_WhenTheEngineTokenIsGone_Answers401()
    {
        await using var factory = new ZoomAppFactory { EngineTokenMissing = true };

        var response = await factory.CreateClient().GetAsync("/api/jobs/job-1");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ThePanel_SignsInThroughTheBrowser()
    {
        await using var factory = new ZoomAppFactory();
        var app = await factory.CreateClient().GetStringAsync("/app.js");

        Assert.Contains("'/zoom/panel-signin'", app);
        Assert.Contains("zoomSdk.openUrl", app);
    }

    private static Task Connect(ZoomAppFactory factory) =>
        factory.Tokens.StoreAsync(
            "clinician-1",
            new ZoomTokenSet("zoom-access", "zoom-refresh", DateTimeOffset.UtcNow.AddHours(1)),
            new ZoomTokenGrant(Core.Zoom.ZoomAccountGate.PersonalAccountsTenant, Core.Zoom.ZoomAccountGate.ByPersonalAccount));

    private static PanelSignin LinkFor(string clinicianId, DateTimeOffset linkedAt) =>
        new(clinicianId, new[]
        {
            new PanelClaim("http://schemas.microsoft.com/identity/claims/objectidentifier", clinicianId),
            new PanelClaim("name", "Dr Smith"),
        }, linkedAt);

    private static HttpClient NoRedirects(ZoomAppFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost/"),
        });

    private static Task<HttpResponseMessage> HomeAs(ZoomAppFactory factory, string zoomUserId)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("X-Zoom-App-Context", MakeContext(zoomUserId));
        return NoRedirects(factory).SendAsync(request);
    }

    // Signed in: the page carries the panel token (#25), the panel's sign-in now
    // that Zoom's panel browser keeps no cookies.
    private static bool SignsIn(HttpResponseMessage response) =>
        response.Content.ReadAsStringAsync().GetAwaiter().GetResult().Contains("<meta name=\"consultologist-panel\"", StringComparison.Ordinal);

    private static IEnumerable<string> Cookies(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values) ? values : Array.Empty<string>();

    private static string MakeContext(string uid)
    {
        var exp = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds();
        var json = $$"""{"uid":"{{uid}}","typ":"meeting","mid":"MEETING-1","exp":{{exp}}}""";
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(ClientSecret));
        var plaintext = Encoding.UTF8.GetBytes(json);
        var iv = RandomNumberGenerator.GetBytes(12);
        var ct = new byte[plaintext.Length];
        var tag = new byte[16];
        using (var gcm = new AesGcm(key, 16))
        {
            gcm.Encrypt(iv, plaintext, ct, tag, Array.Empty<byte>());
        }

        using var raw = new MemoryStream();
        raw.WriteByte((byte)iv.Length);
        raw.Write(iv);
        var aadLen = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(aadLen, 0);
        raw.Write(aadLen);
        var ctLen = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(ctLen, (uint)ct.Length);
        raw.Write(ctLen);
        raw.Write(ct);
        raw.Write(tag);
        return Convert.ToBase64String(raw.ToArray()).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
}
