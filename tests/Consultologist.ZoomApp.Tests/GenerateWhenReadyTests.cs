using System.Net;
using System.Net.Http.Json;

using Consultologist.ZoomApp.Generation;
using Consultologist.ZoomApp.Zoom;

using Xunit;

namespace Consultologist.ZoomApp.Tests;

/// <summary>
/// Generate when ready (#18). Zoom makes the transcript only after the recording is
/// processed, usually after the meeting ends, when there's no panel for the meeting.
/// Pressing Generate before then records a pending request; a poller checks Zoom
/// with the clinician's own token and starts the consult once the transcript
/// exists. (Zoom's transcript webhook needs a Business licence, so polling.)
/// </summary>
public class GenerateWhenReadyTests
{
    private const string Clinician = "clinician-1";

    [Fact]
    public async Task Generate_BeforeZoomHasARecording_RecordsAPendingRequest_AndAnswers202()
    {
        await using var factory = new ZoomAppFactory { TranscriptReady = false };
        await Connect(factory);

        var response = await factory.CreateClient().PostAsync("/api/meeting/MEETING-1/generate", content: null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<PendingBody>())!.Pending);
        var pending = await factory.Pending.GetAsync(Clinician, "MEETING-1");
        Assert.Equal(PendingGeneration.Waiting, pending!.Status);
        Assert.Equal(0, factory.JobStarts);
    }

    [Fact]
    public async Task Generate_UsesTheAudioTranscript_NotTheClosedCaptions()
    {
        await using var factory = new ZoomAppFactory();
        await Connect(factory);

        var response = await factory.CreateClient().PostAsync("/api/meeting/MEETING-2/generate", content: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("/rec/dl/transcript", factory.LastDownload);
    }

    [Fact]
    public async Task Generate_WithOnlyClosedCaptions_WaitsForTheAudioTranscript()
    {
        await using var factory = new ZoomAppFactory { OnlyClosedCaptions = true };
        await Connect(factory);

        var response = await factory.CreateClient().PostAsync("/api/meeting/MEETING-3/generate", content: null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(0, factory.TranscriptDownloads);
    }

    [Fact]
    public async Task Generate_Twice_KeepsOneRequest_WithItsFirstTime()
    {
        await using var factory = new ZoomAppFactory { TranscriptReady = false };
        await Connect(factory);
        var client = factory.CreateClient();

        await client.PostAsync("/api/meeting/MEETING-4/generate", content: null);
        var first = (await factory.Pending.GetAsync(Clinician, "MEETING-4"))!.RequestedAtUtc;
        await client.PostAsync("/api/meeting/MEETING-4/generate", content: null);

        Assert.Equal(first, (await factory.Pending.GetAsync(Clinician, "MEETING-4"))!.RequestedAtUtc);
        Assert.Single(await factory.Pending.ListWaitingAsync());
    }

    [Fact]
    public async Task ThePoller_StartsTheConsult_OnceTheTranscriptExists_AndOnlyOnce()
    {
        await using var factory = new ZoomAppFactory { TranscriptReady = false };
        await Connect(factory);
        await factory.CreateClient().PostAsync("/api/meeting/MEETING-5/generate", content: null);

        await factory.Poller.RunOnceAsync(DateTimeOffset.UtcNow);
        Assert.Equal(0, factory.JobStarts); // still no transcript: still waiting
        Assert.Equal(PendingGeneration.Waiting, (await factory.Pending.GetAsync(Clinician, "MEETING-5"))!.Status);

        factory.TranscriptReady = true;
        await factory.Poller.RunOnceAsync(DateTimeOffset.UtcNow);
        await factory.Poller.RunOnceAsync(DateTimeOffset.UtcNow);

        Assert.Equal(1, factory.JobStarts);
        var done = await factory.Pending.GetAsync(Clinician, "MEETING-5");
        Assert.Equal(PendingGeneration.Started, done!.Status);
        Assert.Equal("job-STARTED", done.JobId);
        Assert.Contains("job-STARTED", await factory.Map.JobsForAsync(Clinician, "MEETING-5"));
    }

    [Fact]
    public async Task ThePoller_ExpiresARequest_After24Hours()
    {
        await using var factory = new ZoomAppFactory { TranscriptReady = false };
        await Connect(factory);
        await factory.CreateClient().PostAsync("/api/meeting/MEETING-6/generate", content: null);

        await factory.Poller.RunOnceAsync(DateTimeOffset.UtcNow.AddHours(25));

        Assert.Equal(PendingGeneration.Expired, (await factory.Pending.GetAsync(Clinician, "MEETING-6"))!.Status);
        Assert.Empty(await factory.Pending.ListWaitingAsync());
    }

    [Fact]
    public async Task ThePoller_WhenTheEngineTokenIsGone_FailsWith_SignInAgain()
    {
        await using var factory = new ZoomAppFactory { TranscriptReady = false };
        await Connect(factory);
        await factory.CreateClient().PostAsync("/api/meeting/MEETING-7/generate", content: null);
        factory.TranscriptReady = true;
        factory.EngineTokenMissing = true;

        await factory.Poller.RunOnceAsync(DateTimeOffset.UtcNow);

        var failed = await factory.Pending.GetAsync(Clinician, "MEETING-7");
        Assert.Equal(PendingGeneration.Failed, failed!.Status);
        Assert.Equal(PendingGeneration.ReasonSignInAgain, failed.Reason);
        Assert.Equal(0, factory.JobStarts);
    }

    [Fact]
    public async Task ThePoller_WhenZoomWasDisconnected_FailsWith_ZoomNotConnected()
    {
        await using var factory = new ZoomAppFactory { TranscriptReady = false };
        await Connect(factory);
        await factory.CreateClient().PostAsync("/api/meeting/MEETING-8/generate", content: null);
        await factory.Tokens.DeleteGrantedAsync("personal", Core.Zoom.ZoomAccountGate.PersonalAccountsTenant);

        await factory.Poller.RunOnceAsync(DateTimeOffset.UtcNow);

        var failed = await factory.Pending.GetAsync(Clinician, "MEETING-8");
        Assert.Equal(PendingGeneration.Failed, failed!.Status);
        Assert.Equal(PendingGeneration.ReasonZoomNotConnected, failed.Reason);
    }

    [Fact]
    public async Task ThePendingEndpoint_SaysWhereTheRequestStands()
    {
        await using var factory = new ZoomAppFactory { TranscriptReady = false };
        await Connect(factory);
        var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync("/api/meeting/MEETING-9/pending")).StatusCode);

        await client.PostAsync("/api/meeting/MEETING-9/generate", content: null);
        var state = await client.GetFromJsonAsync<PendingState>("/api/meeting/MEETING-9/pending");

        Assert.Equal(PendingGeneration.Waiting, state!.Status);
        Assert.Null(state.Reason);
    }

    [Fact]
    public async Task ThePanel_ShowsAPendingRequest()
    {
        await using var factory = new ZoomAppFactory();
        var app = await factory.CreateClient().GetStringAsync("/app.js");

        Assert.Contains("res.status === 202", app);
        Assert.Contains("/pending", app);
    }

    private static Task Connect(ZoomAppFactory factory) =>
        factory.Tokens.StoreAsync(
            Clinician,
            new ZoomTokenSet("zoom-access", "zoom-refresh", DateTimeOffset.UtcNow.AddHours(1)),
            new ZoomTokenGrant(Core.Zoom.ZoomAccountGate.PersonalAccountsTenant, Core.Zoom.ZoomAccountGate.ByPersonalAccount));

    private sealed record PendingBody(bool Pending);
    private sealed record PendingState(string Status, string? Reason, DateTimeOffset RequestedAtUtc);
}
