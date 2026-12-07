using Microsoft.Identity.Client;
using Microsoft.Identity.Web;

namespace Consultologist.ZoomApp.Generation;

/// <summary>
/// Starts pending consults once Zoom has made their meeting's transcript (#18). Zoom
/// makes it only after the recording is processed, usually after the meeting ends,
/// and its "transcript completed" webhook needs a Business licence, so this polls:
/// every <c>Generation:PollSeconds</c> (default 120) it checks each waiting request
/// with the clinician's own Zoom token, starts the consult as the clinician when
/// the transcript exists, and expires a request after <c>Generation:ExpiryHours</c>
/// (default 24). A request that can't be started says why (sign in again, Zoom not
/// connected, needs the web app); an unexpected error leaves it waiting for the
/// next round.
/// </summary>
public sealed class GenerateWhenReady(
    IServiceScopeFactory scopes,
    IPendingGenerations pending,
    IConfiguration config,
    ILogger<GenerateWhenReady> logger) : BackgroundService
{
    private TimeSpan Interval => TimeSpan.FromSeconds(config.GetValue("Generation:PollSeconds", 120));
    private TimeSpan Expiry => TimeSpan.FromHours(config.GetValue("Generation:ExpiryHours", 24));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await RunOnceAsync(DateTimeOffset.UtcNow, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning("Generate-when-ready round failed: {Reason}", e.GetType().Name);
            }
        }
    }

    /// <summary>One round over the waiting requests.</summary>
    public async Task RunOnceAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        foreach (var request in await pending.ListWaitingAsync(ct).ConfigureAwait(false))
        {
            if (now - request.RequestedAtUtc >= Expiry)
            {
                await pending.SetAsync(request with { Status = PendingGeneration.Expired }, ct).ConfigureAwait(false);
                continue;
            }

            await using var scope = scopes.CreateAsyncScope();
            var consults = scope.ServiceProvider.GetRequiredService<TranscriptConsults>();
            try
            {
                var result = await consults.StartAsync(request.ClinicianId, request.MeetingUuid, request.ToPrincipal(), ct).ConfigureAwait(false);
                var next = result.Kind switch
                {
                    StartKind.Started => request with { Status = PendingGeneration.Started, JobId = result.JobId },
                    StartKind.ZoomNotConnected => request with { Status = PendingGeneration.Failed, Reason = PendingGeneration.ReasonZoomNotConnected },
                    StartKind.NeedsWebApp => request with { Status = PendingGeneration.Failed, Reason = PendingGeneration.ReasonNeedsWebApp },
                    _ => null, // no transcript yet: keep waiting
                };
                if (next is not null)
                {
                    await pending.SetAsync(next, ct).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is MicrosoftIdentityWebChallengeUserException or MsalUiRequiredException
                || e.InnerException is MsalUiRequiredException)
            {
                await pending.SetAsync(request with { Status = PendingGeneration.Failed, Reason = PendingGeneration.ReasonSignInAgain }, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning("A pending consult could not be started this round; it stays waiting. {Reason}", e.GetType().Name);
            }
        }
    }
}
