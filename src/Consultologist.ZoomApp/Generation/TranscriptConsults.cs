using System.Security.Claims;

using Consultologist.ZoomApp.Core.Engine;
using Consultologist.ZoomApp.Core.Meetings;
using Consultologist.ZoomApp.Core.Transcript;
using Consultologist.ZoomApp.Zoom;

using Microsoft.Identity.Web;

namespace Consultologist.ZoomApp.Generation;

/// <summary>What happened when a consult was to be started from a meeting's transcript.</summary>
public enum StartKind
{
    Started,
    NoTranscriptYet,
    ZoomNotConnected,
    NeedsWebApp,
}

public sealed record StartResult(StartKind Kind, string? JobId = null, string? StatusUrl = null)
{
    public static readonly StartResult NoTranscriptYet = new(StartKind.NoTranscriptYet);
    public static readonly StartResult ZoomNotConnected = new(StartKind.ZoomNotConnected);
    public static readonly StartResult NeedsWebApp = new(StartKind.NeedsWebApp);
}

/// <summary>
/// Starts a consult from a meeting's Zoom transcript, as the clinician: for the
/// panel's Generate, and for the poller once a pending request's transcript exists
/// (#18). In order: the clinician's Zoom token; whether Zoom has the audio
/// transcript yet (a listing only, cheap, and all the poller needs while waiting);
/// the engine token; whether the pinned package can run on a transcript alone (if
/// not, nothing is downloaded); then the download, the job start and the
/// meeting-to-job record. A missing engine token throws the MSAL challenge, which
/// the caller turns into "sign in again".
/// </summary>
public sealed class TranscriptConsults(
    ZoomTokenProvider zoomTokens,
    ZoomClient zoom,
    EngineApiClient engine,
    IMeetingJobMap map,
    ITokenAcquisition tokenAcquisition,
    IConfiguration config,
    ILogger<TranscriptConsults> logger)
{
    private readonly string _engineScope = config["Engine:AccessAsUserScope"]
        ?? throw new InvalidOperationException("Engine:AccessAsUserScope is not configured.");

    private readonly string _transcriptSlot = config["Engine:TranscriptInputSlot"]
        ?? throw new InvalidOperationException("Engine:TranscriptInputSlot is not configured.");

    public async Task<StartResult> StartAsync(string clinicianId, string meetingUuid, ClaimsPrincipal user, CancellationToken ct = default)
    {
        var zoomToken = await zoomTokens.GetValidTokenAsync(clinicianId, ct).ConfigureAwait(false);
        if (zoomToken is null)
        {
            return StartResult.ZoomNotConnected;
        }

        var transcriptUrl = await zoom.FindTranscriptAsync(zoomToken.AccessToken, meetingUuid, ct).ConfigureAwait(false);
        if (transcriptUrl is null)
        {
            return StartResult.NoTranscriptYet;
        }

        var bearer = await tokenAcquisition.GetAccessTokenForUserAsync(new[] { _engineScope }, user: user).ConfigureAwait(false);

        // A package with an input the app can't fill starts no job, and the clinician
        // is sent to the web app (the engine's 31 design, part 09 § 4.4). If the
        // package can't be read, carry on: the engine still judges the request.
        if (await FitAsync(bearer, ct).ConfigureAwait(false) is { CanRun: false })
        {
            return StartResult.NeedsWebApp;
        }

        var vtt = await zoom.DownloadTranscriptAsync(zoomToken.AccessToken, transcriptUrl, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(vtt))
        {
            return StartResult.NoTranscriptYet;
        }

        var body = TranscriptSubmission.ForTranscript(VttToText.ToText(vtt), _transcriptSlot);
        var started = await engine.StartJobAsync(bearer, body, ct).ConfigureAwait(false);
        await map.RecordAsync(clinicianId, meetingUuid, started.JobId, ct).ConfigureAwait(false);
        return new StartResult(StartKind.Started, started.JobId, started.StatusUrl);
    }

    // The pinned package's fit for the transcript slot; null when the package can't
    // be read (the engine down or refusing, a body that isn't the contract).
    private async Task<PackageFit?> FitAsync(string bearer, CancellationToken ct)
    {
        try
        {
            return PackageFit.For(await engine.GetCurrentPackageAsync(bearer, ct).ConfigureAwait(false), _transcriptSlot);
        }
        catch (Exception e) when (e is EngineApiException or HttpRequestException or System.Text.Json.JsonException)
        {
            logger.LogWarning("Could not read the pinned workflow package; starting the job without the fit check. {Reason}",
                e is EngineApiException api ? $"Engine returned {(int)api.StatusCode}." : e.GetType().Name);
            return null;
        }
    }
}
