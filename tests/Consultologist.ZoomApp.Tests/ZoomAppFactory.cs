using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;

using Consultologist.ZoomApp.Approvals;
using Consultologist.ZoomApp.Core.Engine;
using Consultologist.ZoomApp.Core.Meetings;
using Consultologist.ZoomApp.Zoom;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Web;

using NSubstitute;
using NSubstitute.Extensions;

namespace Consultologist.ZoomApp.Tests;

/// <summary>
/// Hosts the app for endpoint tests: a test Entra principal (clinician-1), a
/// stubbed ITokenAcquisition, and stub engine/Zoom HttpClients. Uses the in-memory
/// stores (no Storage:TableServiceUri), exposed for seeding.
/// </summary>
public sealed class ZoomAppFactory : WebApplicationFactory<Program>
{
    public IClinicianZoomTokens Tokens => Services.GetRequiredService<IClinicianZoomTokens>();
    public IMeetingJobMap Map => Services.GetRequiredService<IMeetingJobMap>();
    public ZoomApprovals Approvals => Services.GetRequiredService<ZoomApprovals>();
    public Consultologist.ZoomApp.Panel.IPanelSignins PanelSignins => Services.GetRequiredService<Consultologist.ZoomApp.Panel.IPanelSignins>();

    /// <summary>The <c>id</c> Zoom's <c>users/me</c> answers (the <c>uid</c> in the app context).</summary>
    public string ZoomUserId { get; init; } = "zoom-user-1";

    /// <summary>When true, Zoom's deep-link API answers 403.</summary>
    public bool DeepLinkFails { get; init; }

    /// <summary>When false, Zoom has no recording for the meeting yet (404, code 3301).</summary>
    public bool TranscriptReady { get; set; } = true;

    /// <summary>When true, the meeting's only VTT file is the closed captions, not the audio transcript.</summary>
    public bool OnlyClosedCaptions { get; init; }

    public Consultologist.ZoomApp.Generation.IPendingGenerations Pending =>
        Services.GetRequiredService<Consultologist.ZoomApp.Generation.IPendingGenerations>();

    public Consultologist.ZoomApp.Generation.GenerateWhenReady Poller =>
        Services.GetRequiredService<Consultologist.ZoomApp.Generation.GenerateWhenReady>();

    /// <summary>When true, requests arrive without a sign-in (as the Zoom panel's do).</summary>
    public bool SignedOut { get; init; }

    /// <summary>When set, the test sign-in is a panel sign-in made for this Zoom user.</summary>
    public string? PanelZoomUser { get; init; }

    /// <summary>When true, engine token acquisition throws the MSAL "sign in again" challenge.</summary>
    public bool EngineTokenMissing { get; set; }

    /// <summary>The Entra tenant (<c>tid</c>) on the test sign-in; null leaves the claim off.</summary>
    public string? SigninTenantId { get; init; } = Core.Zoom.ZoomAccountGate.PersonalAccountsTenant;

    /// <summary>The <c>account_id</c> Zoom's <c>users/me</c> answers.</summary>
    public string? ZoomAccountId { get; init; } = "zoom-account-1";

    /// <summary>The <c>Support:Email</c> setting; null leaves it unset.</summary>
    public string? SupportEmail { get; init; }

    /// <summary>The engine's <c>WorkflowPackages/Current</c> body; null answers 404, as before it was stubbed.</summary>
    public string? CurrentPackageJson { get; init; }

    /// <summary>The email Zoom's <c>users/me</c> answers for the connected account.</summary>
    public string? ZoomUserEmail { get; init; } = "dr.smith@clinic.example";

    /// <summary>The <c>login_types</c> Zoom's <c>users/me</c> answers (27 Microsoft, 101 SSO).</summary>
    public int[] ZoomLoginTypes { get; init; } = { 27 };

    /// <summary>How many times the engine was asked to start a job.</summary>
    public int JobStarts => _jobStarts;

    /// <summary>How many times a transcript was downloaded from Zoom.</summary>
    public int TranscriptDownloads => _transcriptDownloads;

    /// <summary>The path of the last file downloaded from Zoom.</summary>
    public string? LastDownload { get; private set; }

    private int _jobStarts;
    private int _transcriptDownloads;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Engine:ApiHost"] = "https://engine.test/api",
            ["Engine:AccessAsUserScope"] = "api://engine/access_as_user",
            ["Engine:TranscriptInputSlot"] = "consult_draft",
            ["Zoom:ClientId"] = "zoom-client",
            ["Zoom:ClientSecret"] = "test-zoom-client-secret",
            ["Zoom:RedirectUri"] = "https://localhost/zoom/callback",
            ["AzureAd:Instance"] = "https://login.microsoftonline.com/",
            ["AzureAd:TenantId"] = "00000000-0000-0000-0000-000000000000",
            ["AzureAd:ClientId"] = "11111111-1111-1111-1111-111111111111",
            ["AzureAd:CallbackPath"] = "/signin-oidc",
            ["Support:Email"] = SupportEmail,
            // The poller's timer never fires in a test; tests call RunOnceAsync.
            ["Generation:PollSeconds"] = "86400",
        }));

        builder.ConfigureTestServices(services =>
        {
            // Authenticate every request as a fixed clinician.
            services.AddAuthentication("Test")
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", _ => { });
            services.AddSingleton(new TestSignin(SigninTenantId, PanelZoomUser, SignedOut));

            // The engine bearer is stubbed — no real Entra token acquisition.
            var tokenAcquisition = Substitute.For<ITokenAcquisition>();
            // The overload the app calls: (scopes, authenticationScheme, tenantId, user, options).
            tokenAcquisition.GetAccessTokenForUserAsync(
                    Arg.Any<IEnumerable<string>>(), Arg.Any<string?>(), Arg.Any<string?>(),
                    Arg.Any<ClaimsPrincipal?>(), Arg.Any<TokenAcquisitionOptions?>())
                .Returns(_ => EngineTokenMissing
                    ? throw new MicrosoftIdentityWebChallengeUserException(
                        new Microsoft.Identity.Client.MsalUiRequiredException("no_tokens", "No token in the cache."),
                        new[] { "api://engine/access_as_user" })
                    : Task.FromResult("test-bearer"));
            services.RemoveAll<ITokenAcquisition>();
            services.AddSingleton(tokenAcquisition);

            // Stub the engine and Zoom HTTP calls.
            services.AddHttpClient<EngineApiClient>().ConfigurePrimaryHttpMessageHandler(() => new RoutingHandler(EngineStub));
            services.AddHttpClient<ZoomClient>().ConfigurePrimaryHttpMessageHandler(() => new RoutingHandler(ZoomStub));

            services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        });
    }

    private HttpResponseMessage EngineStub(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Get && path.EndsWith("/WorkflowPackages/Current", StringComparison.Ordinal)
            && CurrentPackageJson is { } current)
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(current, Encoding.UTF8, "application/json"),
            };
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/Account/Jobs", StringComparison.Ordinal))
        {
            return Json(new
            {
                jobs = new[]
                {
                    new { jobId = "job-A", status = "Completed", createdAtUtc = DateTimeOffset.UtcNow },
                    new { jobId = "job-B", status = "Completed", createdAtUtc = DateTimeOffset.UtcNow },
                },
                continuationToken = (string?)null,
            });
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/ConsultGenerationJobs", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _jobStarts);
            return Json(new { jobId = "job-STARTED", statusUrl = "https://engine.test/api/ConsultGenerationJobs/job-STARTED" }, HttpStatusCode.Accepted);
        }

        if (request.Method == HttpMethod.Get && path.Contains("/ConsultGenerationJobs/", StringComparison.Ordinal))
        {
            return Json(new { jobId = path[(path.LastIndexOf('/') + 1)..], status = "Completed" });
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private HttpResponseMessage ZoomStub(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        if (request.Method == HttpMethod.Post && uri.AbsolutePath == "/oauth/token")
        {
            return Json(new { access_token = "zoom-access", refresh_token = "zoom-refresh", expires_in = 3600 });
        }

        if (request.Method == HttpMethod.Get && uri.AbsolutePath.EndsWith("/users/me", StringComparison.Ordinal))
        {
            return Json(new { id = ZoomUserId, email = ZoomUserEmail, login_types = ZoomLoginTypes, account_id = ZoomAccountId });
        }

        if (request.Method == HttpMethod.Post && uri.AbsolutePath.EndsWith("/zoomapp/deeplink", StringComparison.Ordinal))
        {
            return DeepLinkFails
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : Json(new { deeplink = "zoommtg://zoom.us/test-deeplink" });
        }

        if (uri.AbsolutePath.EndsWith("/recordings", StringComparison.Ordinal))
        {
            if (!TranscriptReady)
            {
                return Json(new { code = 3301, message = "This recording does not exist." }, HttpStatusCode.NotFound);
            }

            return Json(new
            {
                recording_files = OnlyClosedCaptions
                    ? new[] { new { file_type = "CC", file_extension = "VTT", recording_type = "closed_caption", download_url = "https://zoom.us/rec/dl/captions" } }
                    : new[]
                    {
                        new { file_type = "CC", file_extension = "VTT", recording_type = "closed_caption", download_url = "https://zoom.us/rec/dl/captions" },
                        new { file_type = "TRANSCRIPT", file_extension = "VTT", recording_type = "audio_transcript", download_url = "https://zoom.us/rec/dl/transcript" },
                    },
            });
        }

        if (uri.AbsolutePath.Contains("/rec/dl/", StringComparison.Ordinal))
        {
            LastDownload = uri.AbsolutePath;
            Interlocked.Increment(ref _transcriptDownloads);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("WEBVTT\n\n00:00:00.000 --> 00:00:02.000\n<v Dr Smith>Hello.</v>\n", Encoding.UTF8, "text/vtt"),
            };
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(body) };

    private sealed class RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed record TestSignin(string? TenantId, string? PanelZoomUser, bool SignedOut = false);

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, TestSignin signin)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (signin.SignedOut)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new List<Claim>
            {
                new("http://schemas.microsoft.com/identity/claims/objectidentifier", "clinician-1"),
                new(ClaimTypes.NameIdentifier, "clinician-1"),
                new("preferred_username", "dr.smith@clinic.example"),
            };
            if (signin.TenantId is { } tenant)
            {
                claims.Add(new Claim("http://schemas.microsoft.com/identity/claims/tenantid", tenant));
            }

            if (signin.PanelZoomUser is { } zoomUser)
            {
                claims.Add(new Claim(Consultologist.ZoomApp.Panel.PanelSignin.ZoomUserClaim, zoomUser));
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, "Test")));
        }
    }
}
