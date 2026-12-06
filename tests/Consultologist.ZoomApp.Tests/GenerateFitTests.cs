using System.Net;
using System.Net.Http.Json;

using Consultologist.ZoomApp.Core.Engine;
using Consultologist.ZoomApp.Zoom;

using Xunit;

namespace Consultologist.ZoomApp.Tests;

/// <summary>
/// Leg 2 reads the pinned package before it fetches a transcript: a package the
/// transcript alone can run starts as today, at 30 and 31; one with an input the app
/// can't fill starts nothing and answers the contract's sentence and link.
/// Fictional packages throughout.
/// </summary>
public class GenerateFitTests
{
    private const string NeedsAReferral = """
        {
          "Name": "example-zoom", "Version": "v2026.12.1", "SpecVersion": 31,
          "Inputs": [
            { "Id": "consult_draft", "Label": "Consult draft", "Required": true, "Type": "text",
              "ExpectedContent": "transcript", "Format": { "type": "string" }, "Channel": "transcript" },
            { "Id": "referral_letter", "Label": "Referral letter", "Required": true, "Type": "text",
              "Format": { "type": "string" }, "Channel": null }
          ],
          "Macros": []
        }
        """;

    [Theory]
    [InlineData(30)]
    [InlineData(31)]
    public async Task A_package_the_transcript_can_run_starts_the_job(int specVersion)
    {
        await using var factory = new ZoomAppFactory
        {
            CurrentPackageJson = specVersion == 30 ? CurrentPackageContractTests.At30 : CurrentPackageContractTests.At31,
        };
        await Connect(factory);

        var response = await factory.CreateClient().PostAsync("/api/meeting/MEETING-5/generate", content: null);

        response.EnsureSuccessStatusCode();
        Assert.Equal(1, factory.JobStarts);
        Assert.Contains("job-STARTED", await factory.Map.JobsForAsync("clinician-1", "MEETING-5"));
    }

    [Fact]
    public async Task A_package_with_an_input_the_app_cant_fill_starts_nothing_and_points_at_the_web_app()
    {
        await using var factory = new ZoomAppFactory { CurrentPackageJson = NeedsAReferral };
        await Connect(factory);

        var response = await factory.CreateClient().PostAsync("/api/meeting/MEETING-6/generate", content: null);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<NeedsWebAppBody>();
        Assert.Equal("needs_web_app", body!.Error);
        Assert.Equal("This workflow needs the web app", body.Message);
        Assert.Equal("https://app.consultologist.ai/", body.Link);
        Assert.Equal(0, factory.TranscriptDownloads);
        Assert.Equal(0, factory.JobStarts);
        Assert.Empty(await factory.Map.JobsForAsync("clinician-1", "MEETING-6"));
    }

    [Fact]
    public async Task When_the_package_cant_be_read_the_job_starts_as_before()
    {
        // No Current stub: the engine answers 404, and the engine stays the judge at job start.
        await using var factory = new ZoomAppFactory();
        await Connect(factory);

        var response = await factory.CreateClient().PostAsync("/api/meeting/MEETING-7/generate", content: null);

        response.EnsureSuccessStatusCode();
        Assert.Equal(1, factory.JobStarts);
    }

    private static Task Connect(ZoomAppFactory factory) =>
        factory.Tokens.StoreAsync("clinician-1", new ZoomTokenSet("z", "r", DateTimeOffset.UtcNow.AddHours(1)));

    private sealed record NeedsWebAppBody(string Error, string Message, string Link);
}
