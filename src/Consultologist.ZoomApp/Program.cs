using Consultologist.ZoomApp.Approvals;
using Consultologist.ZoomApp.Core.Engine;
using Consultologist.ZoomApp.Core.Meetings;
using Consultologist.ZoomApp.Core.Security;
using Consultologist.ZoomApp.Core.Transcript;
using Consultologist.ZoomApp.Core.Zoom;
using Consultologist.ZoomApp.Storage;
using Consultologist.ZoomApp.Zoom;

using Azure.Data.Tables;
using Azure.Identity;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Web;

// The operator's command line (approve, reject, withdraw), run locally with az; never part of the web host.
if (args is ["operator", ..])
{
    return await OperatorCommand.RunFromCommandLineAsync(args[1..], Console.Out);
}

var builder = WebApplication.CreateBuilder(args);

// --- Microsoft Entra: sign the clinician in and call the engine AS them. ---
// A confidential web app (auth-code flow) that can acquire a delegated token for
// the engine's access_as_user scope directly — no On-Behalf-Of needed. #610
// refuses app-only tokens, so this is always the clinician's delegated token.
builder.Services
    .AddAuthentication(OpenIdConnectDefaults.AuthenticationScheme)
    .AddMicrosoftIdentityWebApp(builder.Configuration.GetSection("AzureAd"))
    .EnableTokenAcquisitionToCallDownstreamApi()
    .AddInMemoryTokenCaches();

// The app runs inside Zoom's cross-site iframe, so the session cookie must be
// SameSite=None + Secure or the browser drops it and the clinician never stays
// signed in. (Full in-iframe sign-in — correlation/nonce cookies, any pop-out —
// is confirmed against a live Zoom launch during provisioning.)
builder.Services.Configure<CookieAuthenticationOptions>(
    CookieAuthenticationDefaults.AuthenticationScheme,
    options =>
    {
        options.Cookie.SameSite = SameSiteMode.None;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        // Zoom embeds the panel in its own page, so to the panel this cookie is
        // third-party; Chromium (Zoom's browser) keeps it only when Partitioned
        // (CHIPS). In a normal browser, where the app is the top-level site, it
        // behaves as before. Deletions carry it too, so a sign-out removes it (#20).
        options.Cookie.Extensions.Add("Partitioned");
    });

// The panel's fetch calls to /api/* get 401, not a cross-origin redirect to
// Microsoft that fetch cannot follow (ApiChallenge). Wraps Identity.Web's handler.
builder.Services.Configure<Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions>(
    OpenIdConnectDefaults.AuthenticationScheme,
    options => options.Events.OnRedirectToIdentityProvider =
        Consultologist.ZoomApp.Security.ApiChallenge.AnswerApiWith401(options.Events.OnRedirectToIdentityProvider));

builder.Services.AddAuthorization();
builder.Services.AddDataProtection();

// --- The engine client (.Core), base URL from config, delegated bearer per call. ---
builder.Services.AddHttpClient<EngineApiClient>(client =>
{
    var apiHost = builder.Configuration["Engine:ApiHost"]
        ?? throw new InvalidOperationException("Engine:ApiHost is not configured (see appsettings.json).");
    client.BaseAddress = new Uri(apiHost.TrimEnd('/') + "/");
});

// --- Zoom: user-OAuth + transcript fetch; a per-clinician token store. ---
builder.Services.Configure<ZoomOptions>(builder.Configuration.GetSection(ZoomOptions.Section));
builder.Services.AddHttpClient<ZoomClient>();
builder.Services.AddScoped<ZoomTokenProvider>();

// --- Stores: durable (Azure Table, identity-only) when configured, else in-memory
//     for local/dev/test. The Zoom token store is encrypted at rest; the meeting ->
//     job map holds ids only (no PHI). The engine models no meeting, so the map is ours. ---
var tableServiceUri = builder.Configuration["Storage:TableServiceUri"];
if (!string.IsNullOrWhiteSpace(tableServiceUri))
{
    builder.Services.AddSingleton(new TableServiceClient(new Uri(tableServiceUri), new DefaultAzureCredential()));
    builder.Services.AddSingleton<IClinicianZoomTokens, TableClinicianZoomTokens>();
    builder.Services.AddSingleton<IMeetingJobMap, TableMeetingJobMap>();
    builder.Services.AddSingleton<IApprovalRows, TableApprovalRows>();
    builder.Services.AddSingleton<Consultologist.ZoomApp.Panel.IPanelSignins, TablePanelSignins>();
    builder.Services.AddSingleton<Consultologist.ZoomApp.Generation.IPendingGenerations, TablePendingGenerations>();
}
else
{
    builder.Services.AddSingleton<IClinicianZoomTokens, InMemoryClinicianZoomTokens>();
    builder.Services.AddSingleton<IMeetingJobMap, InMemoryMeetingJobMap>();
    builder.Services.AddSingleton<IApprovalRows, InMemoryApprovalRows>();
    builder.Services.AddSingleton<Consultologist.ZoomApp.Panel.IPanelSignins, Consultologist.ZoomApp.Panel.InMemoryPanelSignins>();
    builder.Services.AddSingleton<Consultologist.ZoomApp.Generation.IPendingGenerations, Consultologist.ZoomApp.Generation.InMemoryPendingGenerations>();
}

// Generate when ready (#18): the shared start logic, and the poller that starts a
// pending consult once Zoom has made the meeting's transcript.
builder.Services.AddScoped<Consultologist.ZoomApp.Generation.TranscriptConsults>();
builder.Services.AddSingleton<Consultologist.ZoomApp.Generation.GenerateWhenReady>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Consultologist.ZoomApp.Generation.GenerateWhenReady>());

builder.Services.AddSingleton<ZoomApprovals>();

// --- CSP: the webview is framed by the Zoom client (frame-ancestors); configurable. ---
builder.Services.Configure<CspOptions>(builder.Configuration.GetSection(CspOptions.Section));

// The verified meeting context (from the signed X-Zoom-App-Context), in an encrypted cookie.
builder.Services.AddSingleton<ZoomContextCookie>();

// The panel's sign-in, delivered in the page rather than a cookie (#25).
builder.Services.AddSingleton<Consultologist.ZoomApp.Panel.PanelTokens>();

var app = builder.Build();

// This call's Zoom user and meeting as Zoom verified them, when the panel token
// carried them (HttpContext.Items keys).
const string VerifiedZoomUser = "consultologist.verified-zoom-user";
const string VerifiedMeeting = "consultologist.verified-meeting";

// The Home URL (and every response) carries the CSP so the panel loads framed in
// Zoom; set before static files so index.html carries it. Domain Allow List (the
// Marketplace-side twin) is in the README runbook.
var csp = CspPolicy.Build(app.Services.GetRequiredService<IOptions<CspOptions>>().Value);
app.Use(async (context, next) =>
{
    context.Response.Headers["Content-Security-Policy"] = csp;
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    // Zoom's Marketplace requires these on the Home URL (its OWASP header check).
    // The site is HTTPS-only; no-referrer keeps paths out of other sites' logs.
    context.Response.Headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    await next();
});

// On the Home-URL load Zoom sends the encrypted X-Zoom-App-Context; decrypt it
// (client secret = the key), check exp, and stash the server-verified meeting in
// an encrypted cookie the meeting endpoints trust over the browser's value.
var zoomSecret = app.Services.GetRequiredService<IOptions<ZoomOptions>>().Value.ClientSecret;
app.Use(async (context, next) =>
{
    if ((context.Request.Path == "/" || context.Request.Path == "/index.html")
        && context.Request.Headers.TryGetValue("X-Zoom-App-Context", out var header)
        && ZoomAppContext.TryDecrypt(header.ToString(), zoomSecret, out var zc)
        && zc is not null
        && !zc.IsExpired(DateTimeOffset.UtcNow))
    {
        context.RequestServices.GetRequiredService<ZoomContextCookie>().Write(context, zc);

        // Every open re-decides the panel's sign-in: as the clinician this Zoom user
        // was linked to in their normal browser (/zoom/panel-signin, or a successful
        // Zoom connection) while that connection stands, and otherwise signed out, so
        // a Zoom account switch on the same device never keeps the previous user's
        // sign-in. Zoom itself names the user (the context is encrypted with the
        // app's secret), so no browser-supplied value is trusted.
        var signins = context.RequestServices.GetRequiredService<Consultologist.ZoomApp.Panel.IPanelSignins>();
        var link = string.IsNullOrWhiteSpace(zc.Uid) ? null : await signins.FindAsync(zc.Uid);
        if (link is not null
            && await context.RequestServices.GetRequiredService<IClinicianZoomTokens>().GetGrantAsync(link.ClinicianId) is null)
        {
            await signins.RemoveAsync(zc.Uid);
            link = null;
        }

        // 36 hours after the browser sign-in, the panel signs in through the browser
        // again (Sign in), where the Microsoft policies apply afresh.
        if (link is not null && link.IsExpired(DateTimeOffset.UtcNow))
        {
            link = null;
        }

        // And at every open, Microsoft is asked afresh: the clinician's refresh token
        // is redeemed, bypassing the cached engine token, so a disabled account,
        // revoked sessions or a reset password sign the panel out at the next open
        // rather than when the cached token runs out (up to an hour). Any failure
        // signs the panel out; Sign in then goes through the browser.
        if (link is not null && !await StillSignedInAtMicrosoftAsync(context, link.ToPrincipal(zc.Uid)))
        {
            link = null;
        }

        // Signed in: the page carries the panel token (#25). Zoom's panel browser
        // doesn't keep the app's cookies (#20), so the sign-in travels in the page
        // and the panel's script sends it on every /api call. It's honoured for at
        // most 12 hours and never past the link's 36, and names the meeting Zoom
        // verified for this open. The page isn't cached.
        if (link is not null)
        {
            var now = DateTimeOffset.UtcNow;
            var expires = now + Consultologist.ZoomApp.Panel.PanelTokens.MaxLifetime;
            var token = context.RequestServices.GetRequiredService<Consultologist.ZoomApp.Panel.PanelTokens>().Issue(
                new Consultologist.ZoomApp.Panel.PanelTokenPayload(zc.Uid, zc.Mid, expires < link.ExpiresAtUtc ? expires : link.ExpiresAtUtc));
            var page = await File.ReadAllTextAsync(Path.Combine(app.Environment.WebRootPath, "index.html"));
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsync(page.Replace(
                "</head>", $"  <meta name=\"consultologist-panel\" content=\"{token}\" />\n</head>", StringComparison.Ordinal));
            return;
        }

        await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }

    await next();
});

app.UseDefaultFiles();   // serve wwwroot/index.html at "/" (the Zoom Home URL)
app.UseStaticFiles();
app.UseAuthentication();

// The panel's /api calls carry the panel token (#25) instead of a cookie. A genuine,
// unexpired token is honoured while its Zoom user's link stands (the Zoom
// connection, the 36 hours): the call is signed in as the linked clinician, and the
// token's Zoom user and meeting are this call's verified context. A token that
// isn't honoured answers 401 (panel-sign-in-ended); the panel then offers Sign in.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api")
        && context.Request.Headers.TryGetValue(Consultologist.ZoomApp.Panel.PanelTokens.Header, out var sent))
    {
        var now = DateTimeOffset.UtcNow;
        var payload = context.RequestServices.GetRequiredService<Consultologist.ZoomApp.Panel.PanelTokens>().Read(sent.ToString(), now);
        var link = payload is null ? null
            : await context.RequestServices.GetRequiredService<Consultologist.ZoomApp.Panel.IPanelSignins>().FindAsync(payload.Uid);
        var standing = link is not null && !link.IsExpired(now)
            && await context.RequestServices.GetRequiredService<IClinicianZoomTokens>().GetGrantAsync(link.ClinicianId) is not null;
        if (!standing)
        {
            Consultologist.ZoomApp.Security.ApiChallenge.Refuse(
                context.Response, Consultologist.ZoomApp.Security.ApiChallenge.PanelSignInEnded);
            return;
        }

        context.User = link!.ToPrincipal(payload!.Uid);
        context.Items[VerifiedZoomUser] = payload.Uid;
        context.Items[VerifiedMeeting] = payload.Mid;
    }

    await next();
});

// A panel sign-in is good only for the Zoom user whose open made it: an /api call
// whose current open (the verified context cookie) is another Zoom user's, or none,
// answers 401. Browser sign-ins carry no Zoom user and pass.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api")
        && Consultologist.ZoomApp.Panel.PanelSignin.IsForAnotherZoomUser(
            context.User,
            context.Items[VerifiedZoomUser] as string
                ?? context.RequestServices.GetRequiredService<ZoomContextCookie>().Read(context)?.Uid))
    {
        Consultologist.ZoomApp.Security.ApiChallenge.Refuse(
            context.Response, Consultologist.ZoomApp.Security.ApiChallenge.DifferentZoomUser);
        return;
    }

    await next();
});

app.UseAuthorization();

// The engine token comes from an in-memory cache that a restart empties (#16). An
// /api call that then can't get one answers 401, so the panel signs in again,
// rather than failing with 500.
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (Exception e) when (context.Request.Path.StartsWithSegments("/api") && !context.Response.HasStarted && NeedsSignInAgain(e))
    {
        context.Response.Clear();
        Consultologist.ZoomApp.Security.ApiChallenge.Refuse(
            context.Response, Consultologist.ZoomApp.Security.ApiChallenge.SignInAgain);
    }
});

var engineScope = app.Configuration["Engine:AccessAsUserScope"]
    ?? throw new InvalidOperationException("Engine:AccessAsUserScope is not configured.");
var transcriptSlot = app.Configuration["Engine:TranscriptInputSlot"]
    ?? throw new InvalidOperationException("Engine:TranscriptInputSlot is not configured.");

// Where the browser returns after connecting Zoom, when the panel sign-in sent it.
const string ReturnCookie = "zoom_return";

// ----- Sign-in for the panel -----

// A browser sign-in. Signed out, the authorization challenge redirects to Microsoft
// and back; signed in, this returns to the home page, or to the panel sign-in when
// that sent the browser here (then=panel). Only those two places, so it can't be
// used to redirect anywhere else.
app.MapGet("/signin", (string? then) =>
    Results.Redirect(then == "panel" ? "/zoom/panel-signin" : "/")).RequireAuthorization();

// Sign the Zoom panel in. Microsoft's sign-in page refuses to be framed, so the
// panel opens this in the clinician's normal browser (zoomSdk.openUrl). Here, after
// a Microsoft sign-in and with an approved Zoom connection, it records "this Zoom
// user is this clinician" and sends the browser back to Zoom by a deep link. Zoom
// reopens the panel, whose encrypted context names the Zoom user, and the Home-URL
// load signs the panel in (above). Without a connection it connects Zoom first;
// without an engine token (the cache was emptied) it signs the browser in again.
app.MapGet("/zoom/panel-signin", async (
    HttpContext http, System.Security.Claims.ClaimsPrincipal user,
    IClinicianZoomTokens tokens, ZoomTokenProvider zoomTokens, ZoomClient zoom,
    Consultologist.ZoomApp.Panel.IPanelSignins signins, ITokenAcquisition tokenAcquisition, CancellationToken ct) =>
{
    var clinician = Clinician(user);
    var zoomToken = await tokens.GetGrantAsync(clinician, ct) is null ? null : await zoomTokens.GetValidTokenAsync(clinician, ct);
    if (zoomToken is null)
    {
        http.Response.Cookies.Append(ReturnCookie, "panel", new CookieOptions
        {
            HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, MaxAge = TimeSpan.FromMinutes(15), IsEssential = true,
        });
        return Results.Redirect("/zoom/connect");
    }

    try
    {
        await tokenAcquisition.GetAccessTokenForUserAsync(new[] { engineScope }, user: user);
    }
    catch (Exception e) when (NeedsSignInAgain(e))
    {
        await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.Redirect("/signin?then=panel");
    }

    var account = await zoom.GetUserAsync(zoomToken.AccessToken, ct);
    if (ZoomAccountGate.HasOtherSignIn(account))
    {
        return Page(ZoomAccountGate.HasAnotherWayIn, StatusCodes.Status403Forbidden);
    }

    if (string.IsNullOrWhiteSpace(account.Id))
    {
        return Page("Zoom didn't say which Zoom user you are, so the panel can't be signed in. Try again.", StatusCodes.Status502BadGateway);
    }

    await signins.SetAsync(account.Id, Consultologist.ZoomApp.Panel.PanelSignin.From(clinician, user, DateTimeOffset.UtcNow), ct);
    var deepLink = await zoom.CreateDeepLinkAsync(zoomToken.AccessToken, ct);
    return deepLink is not null
        ? Results.Redirect(deepLink)
        : Page("You're signed in. Return to Zoom and open Consultologist again.", StatusCodes.Status200OK);
}).RequireAuthorization();

// ----- Zoom OAuth (Leg 2 connect) -----

// Send the clinician to Zoom to grant cloud_recording:read.
app.MapGet("/zoom/connect", (System.Security.Claims.ClaimsPrincipal user, ZoomClient zoom) =>
    Results.Redirect(zoom.BuildAuthorizeUrl(state: Clinician(user)))).RequireAuthorization();

// Zoom returns here with a code. The token is kept only for a Zoom account the
// account rule admits (ZoomAccountGate): Microsoft for a personal Consultologist
// account; for an organisational one, SSO in the Zoom account paired with the
// organisation, or Microsoft as an approved exception; the email always the
// clinician's own. A refusal an operator could approve leaves a request, and the
// page gives its reference to quote to support. Nothing is kept on any refusal.
app.MapGet("/zoom/callback", async (
    string code, string? state, HttpContext http, System.Security.Claims.ClaimsPrincipal user,
    ZoomClient zoom, IClinicianZoomTokens tokens, ZoomApprovals approvals,
    Consultologist.ZoomApp.Panel.IPanelSignins signins, IConfiguration config, CancellationToken ct) =>
{
    var clinician = Clinician(user);
    var tenant = user.GetTenantId();
    var set = await zoom.ExchangeCodeAsync(code, ct);
    var account = await zoom.GetUserAsync(set.AccessToken, ct);
    var approved = string.IsNullOrWhiteSpace(tenant) ? ZoomApprovalsFor.None : await approvals.ForAsync(tenant, clinician, ct);
    var decision = ZoomAccountGate.Check(account, new ClinicianSignin(tenant, SigninEmails(user)), approved);
    if (decision.Allowed)
    {
        await tokens.StoreAsync(clinician, set, new ZoomTokenGrant(tenant!, decision.AllowedBy!), ct);

        // The connection also links this Zoom user to the clinician, so the panel
        // signs in by itself the next time Zoom opens it.
        if (!string.IsNullOrWhiteSpace(account.Id))
        {
            await signins.SetAsync(account.Id, Consultologist.ZoomApp.Panel.PanelSignin.From(clinician, user, DateTimeOffset.UtcNow), ct);
        }

        if (http.Request.Cookies[ReturnCookie] == "panel")
        {
            http.Response.Cookies.Delete(ReturnCookie, new CookieOptions { Secure = true, SameSite = SameSiteMode.Lax });
            return Results.Redirect("/zoom/panel-signin");
        }

        return Results.Redirect("/");
    }

    var paragraphs = new List<string> { decision.Refusal! };
    if (decision.Request is { } kind)
    {
        var email = SigninEmails(user).FirstOrDefault(e => !string.IsNullOrWhiteSpace(e));
        var reference = await approvals.RequestAsync(kind, clinician, tenant!, account.AccountId!, email, ct);
        var support = config["Support:Email"];
        paragraphs.Add(string.IsNullOrWhiteSpace(support)
            ? $"To ask for it, contact Consultologist support and quote the reference {reference}."
            : $"To ask for it, email {support} and quote the reference {reference}.");
    }

    return Results.Content(
        Consultologist.ZoomApp.Security.HtmlPage.Render(paragraphs, backLink: true),
        "text/html", System.Text.Encoding.UTF8, StatusCodes.Status403Forbidden);
}).RequireAuthorization();

// ----- The panel-facing API (the only surface the browser calls) -----

// The server-verified meeting (from the signed X-Zoom-App-Context) — the panel
// prefers this over the browser's getMeetingUUID.
app.MapGet("/api/meeting/context", (HttpContext http, ZoomContextCookie contextCookie) =>
{
    var verified = VerifiedMeetingId(http, contextCookie);
    return Results.Ok(new { meetingId = verified, inMeeting = !string.IsNullOrEmpty(verified) });
}).RequireAuthorization();

// Leg 1: the clinician's consults for this meeting.
app.MapGet("/api/meeting/{uuid}/consults", async (
    string uuid, HttpContext http, System.Security.Claims.ClaimsPrincipal user,
    EngineApiClient engine, IMeetingJobMap map, ZoomContextCookie contextCookie,
    ITokenAcquisition tokenAcquisition, CancellationToken ct) =>
{
    if (MeetingMismatch(contextCookie, http, uuid) is { } mismatch)
    {
        return mismatch;
    }

    var clinician = Clinician(user);
    var jobIds = await map.JobsForAsync(clinician, uuid, ct);
    if (jobIds.Count == 0)
    {
        return Results.Ok(Array.Empty<AccountJobSummaryResponse>());
    }

    var bearer = await tokenAcquisition.GetAccessTokenForUserAsync(new[] { engineScope }, user: user);
    var page = await engine.ListJobsAsync(bearer, limit: 50, ct: ct);
    var set = jobIds.ToHashSet(StringComparer.Ordinal);
    return Results.Ok(page.Jobs.Where(j => set.Contains(j.JobId)).ToArray());
}).RequireAuthorization();

// Leg 2: start a consult from the meeting's Zoom transcript, as the clinician. Zoom
// makes the transcript only after the recording is processed, usually after the
// meeting ends, so pressing Generate before then records a pending request (202)
// and the poller starts the consult when the transcript exists (#18).
app.MapPost("/api/meeting/{uuid}/generate", async (
    string uuid, HttpContext http, System.Security.Claims.ClaimsPrincipal user,
    Consultologist.ZoomApp.Generation.TranscriptConsults consults,
    Consultologist.ZoomApp.Generation.IPendingGenerations pending,
    ZoomContextCookie contextCookie, CancellationToken ct) =>
{
    if (MeetingMismatch(contextCookie, http, uuid) is { } mismatch)
    {
        return mismatch;
    }

    var clinician = Clinician(user);
    var result = await consults.StartAsync(clinician, uuid, user, ct);
    switch (result.Kind)
    {
        case Consultologist.ZoomApp.Generation.StartKind.ZoomNotConnected:
            return Results.Json(new { error = "zoom_not_connected" }, statusCode: StatusCodes.Status409Conflict);
        case Consultologist.ZoomApp.Generation.StartKind.NeedsWebApp:
            return Results.Json(
                new { error = "needs_web_app", message = PackageFit.NeedsWebApp, link = PackageFit.WebApp.ToString() },
                statusCode: StatusCodes.Status422UnprocessableEntity);
        case Consultologist.ZoomApp.Generation.StartKind.NoTranscriptYet:
            // Keep one request per meeting, with the time it was first made.
            if (await pending.GetAsync(clinician, uuid, ct) is not { Status: Consultologist.ZoomApp.Generation.PendingGeneration.Waiting })
            {
                await pending.SetAsync(new Consultologist.ZoomApp.Generation.PendingGeneration(
                    clinician, uuid, DateTimeOffset.UtcNow,
                    Consultologist.ZoomApp.Panel.PanelSignin.From(clinician, user, DateTimeOffset.UtcNow).Claims,
                    Consultologist.ZoomApp.Generation.PendingGeneration.Waiting), ct);
            }

            return Results.Json(new { pending = true }, statusCode: StatusCodes.Status202Accepted);
        default:
            return Results.Ok(new { jobId = result.JobId, statusUrl = result.StatusUrl });
    }
}).RequireAuthorization();

// Where a Generate pressed before the transcript existed stands: waiting, started,
// failed (with a reason to act on) or expired; 204 when there is none.
app.MapGet("/api/meeting/{uuid}/pending", async (
    string uuid, HttpContext http, System.Security.Claims.ClaimsPrincipal user,
    Consultologist.ZoomApp.Generation.IPendingGenerations pending, ZoomContextCookie contextCookie, CancellationToken ct) =>
{
    if (MeetingMismatch(contextCookie, http, uuid) is { } mismatch)
    {
        return mismatch;
    }

    return await pending.GetAsync(Clinician(user), uuid, ct) is { } request
        ? Results.Ok(new { status = request.Status, reason = request.Reason, requestedAtUtc = request.RequestedAtUtc })
        : Results.NoContent();
}).RequireAuthorization();

// Poll a job (status + deliverable) for the panel.
app.MapGet("/api/jobs/{jobId}", async (
    string jobId, System.Security.Claims.ClaimsPrincipal user,
    EngineApiClient engine, ITokenAcquisition tokenAcquisition, CancellationToken ct) =>
{
    var bearer = await tokenAcquisition.GetAccessTokenForUserAsync(new[] { engineScope }, user: user);
    var job = await engine.GetJobAsync(bearer, jobId, ct);
    return Results.Ok(job);
}).RequireAuthorization();

app.Run();
return 0;

// Whether Microsoft still issues the clinician an engine token, asked afresh
// (ForceRefresh redeems the refresh token instead of returning a cached token).
static async Task<bool> StillSignedInAtMicrosoftAsync(HttpContext context, System.Security.Claims.ClaimsPrincipal panelUser)
{
    var scope = context.RequestServices.GetRequiredService<IConfiguration>()["Engine:AccessAsUserScope"];
    try
    {
        await context.RequestServices.GetRequiredService<ITokenAcquisition>().GetAccessTokenForUserAsync(
            new[] { scope! }, user: panelUser, tokenAcquisitionOptions: new TokenAcquisitionOptions { ForceRefresh = true });
        return true;
    }
    catch (Exception e)
    {
        context.RequestServices.GetRequiredService<ILogger<Program>>().LogInformation(
            "The panel was signed out: Microsoft did not issue a fresh engine token ({Reason}).", e.GetType().Name);
        return false;
    }
}

// The engine token isn't in the cache: the clinician must sign in again.
static bool NeedsSignInAgain(Exception e) =>
    e is MicrosoftIdentityWebChallengeUserException or Microsoft.Identity.Client.MsalUiRequiredException
    || e.InnerException is Microsoft.Identity.Client.MsalUiRequiredException;

// A small page for the clinician's browser.
static IResult Page(string message, int status) =>
    Results.Content(
        Consultologist.ZoomApp.Security.HtmlPage.Render(new[] { message }),
        "text/html", System.Text.Encoding.UTF8, status);

// The clinician's stable id — the Entra object id — keys both the Zoom token
// store and the meeting->job map.
static string Clinician(System.Security.Claims.ClaimsPrincipal user) =>
    user.GetObjectId() ?? throw new InvalidOperationException("No Entra object id on the signed-in user.");

// The addresses on the clinician's Entra sign-in that a Zoom account's email may match.
static IEnumerable<string?> SigninEmails(System.Security.Claims.ClaimsPrincipal user) =>
    new[] { "email", System.Security.Claims.ClaimTypes.Email, "preferred_username", "upn", System.Security.Claims.ClaimTypes.Upn }
        .SelectMany(type => user.FindAll(type)).Select(c => (string?)c.Value);

// The meeting Zoom verified for this call: from the panel token (#25), else the
// meeting cookie (a browser that keeps it).
static string? VerifiedMeetingId(HttpContext http, ZoomContextCookie contextCookie) =>
    http.Items[VerifiedMeeting] as string ?? contextCookie.Read(http)?.Mid;

// When Zoom signed a meeting context, the requested meeting must be that one —
// the browser cannot substitute another. Absent a verified context (local dev,
// or the header not sent) the request proceeds on the browser-supplied uuid.
static IResult? MeetingMismatch(ZoomContextCookie contextCookie, HttpContext http, string uuid)
{
    var verified = VerifiedMeetingId(http, contextCookie);
    return !string.IsNullOrEmpty(verified) && !string.Equals(verified, uuid, StringComparison.Ordinal)
        ? Results.Json(new { error = "meeting_context_mismatch" }, statusCode: StatusCodes.Status403Forbidden)
        : null;
}

// Exposed so the integration tests can host the app with WebApplicationFactory.
public partial class Program;
