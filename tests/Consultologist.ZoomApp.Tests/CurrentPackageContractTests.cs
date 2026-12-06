using System.Net;
using System.Text;
using System.Text.Json;

using Consultologist.ZoomApp.Core.Engine;

using Xunit;

namespace Consultologist.ZoomApp.Tests;

/// <summary>
/// <c>GET WorkflowPackages/Current</c> as the engine answers it (records serialise
/// PascalCase) at specVersion 30 and 31. The contract changes by addition only:
/// 31 adds the trailing <c>Format</c> and <c>Channel</c> on each input and always
/// sends <c>Macros: []</c>. Fictional packages throughout.
/// </summary>
public class CurrentPackageContractTests
{
    internal const string At30 = """
        {
          "Name": "example-zoom",
          "Version": "v2026.11.1",
          "SpecVersion": 30,
          "Blocks": [ { "Id": "summary", "Name": "Summary" } ],
          "Inputs": [
            { "Id": "consult_draft", "Label": "Consult draft", "Required": true, "Type": "text",
              "Values": null, "Items": null, "Fields": null, "ExpectedContent": "transcript", "Types": [ "text", "array" ] },
            { "Id": "tone", "Label": "Tone", "Required": false, "Type": "enum",
              "Values": [ "brief", "detailed" ], "Items": null, "Fields": null, "ExpectedContent": null, "Types": null }
          ],
          "Results": [ { "Id": "note", "Label": "Note" } ],
          "Title": "Example Zoom package",
          "Macros": [ { "Id": "safety_netting", "Label": "Safety-netting advice", "Default": true } ]
        }
        """;

    internal const string At31 = """
        {
          "Name": "example-zoom",
          "Version": "v2026.12.1",
          "SpecVersion": 31,
          "Blocks": [ { "Id": "node.summary", "Name": "Summary" } ],
          "Inputs": [
            { "Id": "consult_draft", "Label": "Consult draft", "Required": true, "Type": "text",
              "Values": null, "Items": null, "Fields": null, "ExpectedContent": "transcript", "Types": null,
              "Format": { "$id": "urn:consultologist:format:plaintext", "type": "string", "contentMediaType": "text/plain" },
              "Channel": "transcript" },
            { "Id": "tone", "Label": "Tone", "Required": false, "Type": "enum",
              "Values": [ "brief", "detailed" ], "Items": null, "Fields": null, "ExpectedContent": null, "Types": null,
              "Format": { "type": [ "string", "null" ], "oneOf": [
                { "const": "brief", "title": "Brief" }, { "const": "detailed", "title": "Detailed" }, { "const": null } ] },
              "Channel": null },
            { "Id": "include_safety_netting", "Label": "Safety-netting advice", "Required": false, "Type": "boolean",
              "Values": null, "Items": null, "Fields": null, "ExpectedContent": null, "Types": null,
              "Format": { "type": [ "boolean", "null" ] }, "Channel": null }
          ],
          "Results": [ { "Id": "deliverable.note", "Label": "Note" } ],
          "Title": "Example Zoom package",
          "Macros": []
        }
        """;

    [Fact]
    public async Task A_31_input_carries_its_format_and_channel()
    {
        var package = await ReadAsync(At31);

        Assert.Equal(31, package.SpecVersion);
        var draft = package.Inputs![0];
        Assert.Equal("transcript", draft.Channel);
        Assert.Equal("transcript", draft.ExpectedContent);
        Assert.Null(draft.Types);
        Assert.Equal(JsonValueKind.Object, draft.Format!.Value.ValueKind);
        Assert.Equal("urn:consultologist:format:plaintext", draft.Format.Value.GetProperty("$id").GetString());

        var tone = package.Inputs[1];
        Assert.Equal(["brief", "detailed"], tone.Values!);
        Assert.Equal(3, tone.Format!.Value.GetProperty("oneOf").GetArrayLength());
        Assert.Null(tone.Channel);
    }

    [Fact]
    public async Task A_31_package_answers_an_empty_macros_list_meaning_no_choices()
    {
        var package = await ReadAsync(At31);

        Assert.NotNull(package.Macros);
        Assert.Empty(package.Macros!);
    }

    [Fact]
    public async Task A_30_input_has_no_format_or_channel_and_keeps_what_it_had()
    {
        var package = await ReadAsync(At30);

        var draft = package.Inputs![0];
        Assert.Null(draft.Format);
        Assert.Null(draft.Channel);
        Assert.Equal("transcript", draft.ExpectedContent);
        Assert.Equal(["text", "array"], draft.Types!);
        Assert.Equal("Safety-netting advice", Assert.Single(package.Macros!).Label);
    }

    [Fact]
    public void The_input_record_mirrors_the_engines_members_in_order()
    {
        var names = typeof(WorkflowPackageInputResponse).GetConstructors().Single()
            .GetParameters().Select(p => p.Name!).ToArray();

        Assert.Equal(
            ["Id", "Label", "Required", "Type", "Values", "Items", "Fields", "ExpectedContent", "Types", "Format", "Channel"],
            names);
    }

    internal static async Task<WorkflowPackageResponse> ReadAsync(string body)
    {
        var http = new HttpClient(new FixedHandler(body)) { BaseAddress = new Uri("https://engine.test/api/") };
        return await new EngineApiClient(http).GetCurrentPackageAsync("test-bearer");
    }

    private sealed class FixedHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/api/WorkflowPackages/Current", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
