using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

using Consultologist.ZoomApp.Panel;
using Consultologist.ZoomApp.Zoom;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

using Xunit;

namespace Consultologist.ZoomApp.Tests;

/// <summary>
/// The panel's sign-in as a token delivered in the page (#25). Zoom's panel browser
/// doesn't keep the app's cookies (#20), so a signed-in open returns the page with
/// the token in a meta tag, and the panel sends it on every /api call. These run
/// signed out, as the panel's requests arrive.
/// </summary>
public class PanelTokenTests
{
    private const string ClientSecret = "test-zoom-client-secret";

    [Fact]
    public async Task ASignedInOpen_PutsAPanelTokenInThePage_NotCached()
    {
        await using var factory = await Linked();

        var response = await Open(factory, "zoom-user-1");

        Assert.NotNull(TokenIn(await response.Content.ReadAsStringAsync()));
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task AnOpenForAnUnlinkedZoomUser_PutsNoTokenInThePage()
    {
        await using var factory = await Linked();

        var response = await Open(factory, "zoom-user-2");

        Assert.Null(TokenIn(await response.Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task AnApiCall_WithThePanelToken_IsSignedIn_AndGetsTheVerifiedMeeting()
    {
        await using var factory = await Linked();
        var token = TokenIn(await (await Open(factory, "zoom-user-1")).Content.ReadAsStringAsync());

        var response = await Call(factory, "/api/meeting/context", token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("MEETING-1", (await response.Content.ReadFromJsonAsync<ContextResult>())!.MeetingId);
    }

    [Fact]
    public async Task AnApiCall_WithoutAToken_IsRefused()
    {
        await using var factory = await Linked();

        var response = await Call(factory, "/api/meeting/context", token: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ATamperedToken_IsRefused_WithAReason()
    {
        await using var factory = await Linked();
        var token = TokenIn(await (await Open(factory, "zoom-user-1")).Content.ReadAsStringAsync())!;
        var tampered = token[..^4] + (token.EndsWith("AAAA", StringComparison.Ordinal) ? "BBBB" : "AAAA");

        var response = await Call(factory, "/api/meeting/context", tampered);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("panel-sign-in-ended", response.Headers.GetValues(Security.ApiChallenge.ReasonHeader).Single());
    }

    [Fact]
    public async Task AnExpiredToken_IsRefused()
    {
        await using var factory = await Linked();
        var token = factory.Services.GetRequiredService<PanelTokens>()
            .Issue(new PanelTokenPayload("zoom-user-1", "MEETING-1", DateTimeOffset.UtcNow.AddMinutes(-1)));

        var response = await Call(factory, "/api/meeting/context", token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AToken_StopsWorking_WhenTheConnectionIsWithdrawn()
    {
        await using var factory = await Linked();
        var token = TokenIn(await (await Open(factory, "zoom-user-1")).Content.ReadAsStringAsync());
        await factory.Tokens.DeleteGrantedAsync("personal", Core.Zoom.ZoomAccountGate.PersonalAccountsTenant);

        var response = await Call(factory, "/api/meeting/context", token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AToken_LastsAtMostTwelveHours_AndNeverPastTheLinksThirtySix()
    {
        await using var factory = await Linked(linkedAt: DateTimeOffset.UtcNow.AddHours(-30)); // 6 hours of the link left
        var token = TokenIn(await (await Open(factory, "zoom-user-1")).Content.ReadAsStringAsync());

        var payload = factory.Services.GetRequiredService<PanelTokens>().Read(token, DateTimeOffset.UtcNow);

        var linkEnds = DateTimeOffset.UtcNow.AddHours(6);
        Assert.InRange(payload!.ExpiresAtUtc, linkEnds.AddMinutes(-1), linkEnds.AddMinutes(1));
    }

    [Fact]
    public async Task TheTokensMeeting_BindsTheMeetingEndpoints()
    {
        await using var factory = await Linked();
        var token = TokenIn(await (await Open(factory, "zoom-user-1")).Content.ReadAsStringAsync());

        var response = await Call(factory, "/api/meeting/MEETING-OTHER/consults", token);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ThePanelScript_SendsTheToken()
    {
        await using var factory = new ZoomAppFactory();
        var app = await factory.CreateClient().GetStringAsync("/app.js");

        Assert.Contains("meta[name=\"consultologist-panel\"]", app);
        Assert.Contains("X-Consultologist-Panel", app);
    }

    private static async Task<ZoomAppFactory> Linked(DateTimeOffset? linkedAt = null)
    {
        var factory = new ZoomAppFactory { SignedOut = true };
        await factory.Tokens.StoreAsync(
            "clinician-1",
            new ZoomTokenSet("zoom-access", "zoom-refresh", DateTimeOffset.UtcNow.AddHours(1)),
            new ZoomTokenGrant(Core.Zoom.ZoomAccountGate.PersonalAccountsTenant, Core.Zoom.ZoomAccountGate.ByPersonalAccount));
        await factory.PanelSignins.SetAsync("zoom-user-1", new PanelSignin("clinician-1", new[]
        {
            new PanelClaim("http://schemas.microsoft.com/identity/claims/objectidentifier", "clinician-1"),
            new PanelClaim("name", "Dr Smith"),
        }, linkedAt ?? DateTimeOffset.UtcNow));
        return factory;
    }

    private static Task<HttpResponseMessage> Open(ZoomAppFactory factory, string zoomUserId)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("X-Zoom-App-Context", MakeContext(zoomUserId));
        return Client(factory).SendAsync(request);
    }

    private static Task<HttpResponseMessage> Call(ZoomAppFactory factory, string path, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null)
        {
            request.Headers.Add(PanelTokens.Header, token);
        }

        return Client(factory).SendAsync(request);
    }

    private static HttpClient Client(ZoomAppFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false, // the panel's browser keeps none (#20)
            BaseAddress = new Uri("https://localhost/"),
        });

    private static string? TokenIn(string html) =>
        Regex.Match(html, "<meta name=\"consultologist-panel\" content=\"([^\"]+)\"") is { Success: true } m ? m.Groups[1].Value : null;

    private sealed record ContextResult(string? MeetingId, bool InMeeting);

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
