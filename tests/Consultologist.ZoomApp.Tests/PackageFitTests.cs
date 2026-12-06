using Consultologist.ZoomApp.Core.Engine;

using Xunit;

namespace Consultologist.ZoomApp.Tests;

/// <summary>
/// Whether the app can run the pinned package with the meeting transcript alone.
/// It fills one slot and renders nothing else, so any other required input is one
/// it can't fill, and the clinician is sent to the web app (part 09 § 4.4 of the
/// engine's 31 design). Fictional packages throughout.
/// </summary>
public class PackageFitTests
{
    private const string Slot = "consult_draft";

    [Fact]
    public void The_sentence_and_link_are_the_contracts()
    {
        Assert.Equal("This workflow needs the web app", PackageFit.NeedsWebApp);
        Assert.Equal("https://app.consultologist.ai/", PackageFit.WebApp.ToString());
    }

    [Fact]
    public void A_package_that_declares_no_inputs_runs_on_the_frozen_single_draft()
    {
        var fit = PackageFit.For(new WorkflowPackageResponse("example-zoom", "v2026.1.1", 6), Slot);

        Assert.True(fit.CanRun);
        Assert.Empty(fit.Unfillable);
    }

    [Fact]
    public async Task A_30_package_with_the_slot_and_only_optional_inputs_and_macros_runs()
    {
        var fit = PackageFit.For(await CurrentPackageContractTests.ReadAsync(CurrentPackageContractTests.At30), Slot);

        Assert.True(fit.CanRun);
    }

    [Fact]
    public async Task A_31_package_with_optional_enum_and_boolean_inputs_and_empty_macros_runs()
    {
        // The optional boolean is left unset, which the engine reads as null.
        var fit = PackageFit.For(await CurrentPackageContractTests.ReadAsync(CurrentPackageContractTests.At31), Slot);

        Assert.True(fit.CanRun);
    }

    [Theory]
    [InlineData(30, null)]
    [InlineData(31, "image")]
    [InlineData(31, null)]
    public void Another_required_input_needs_the_web_app(int specVersion, string? channel)
    {
        var package = Package(specVersion,
            Input(Slot, required: true, channel: specVersion >= 31 ? "transcript" : null),
            Input("referral_letter", required: true, channel: channel));

        var fit = PackageFit.For(package, Slot);

        Assert.False(fit.CanRun);
        Assert.Equal(["referral_letter"], fit.Unfillable);
    }

    [Fact]
    public void A_package_without_the_transcript_slot_needs_the_web_app()
    {
        var fit = PackageFit.For(Package(31, Input("history", required: false)), Slot);

        Assert.False(fit.CanRun);
        Assert.Equal([Slot], fit.Unfillable);
    }

    [Theory]
    [InlineData("image")]
    [InlineData("form")]
    [InlineData("ambient-note")]
    public void A_31_slot_on_another_channel_needs_the_web_app(string channel)
    {
        var fit = PackageFit.For(Package(31, Input(Slot, required: true, channel: channel)), Slot);

        Assert.False(fit.CanRun);
        Assert.Equal([Slot], fit.Unfillable);
    }

    [Fact]
    public void A_31_slot_with_no_channel_takes_the_transcript_as_today()
    {
        var fit = PackageFit.For(Package(31, Input(Slot, required: true, channel: null)), Slot);

        Assert.True(fit.CanRun);
    }

    private static WorkflowPackageResponse Package(int specVersion, params WorkflowPackageInputResponse[] inputs) =>
        new("example-zoom", "v2026.12.1", specVersion, inputs, specVersion >= 31 ? [] : null);

    private static WorkflowPackageInputResponse Input(string id, bool required, string? channel = null) =>
        new(id, id, required, WorkflowInputTypes.Text, ExpectedContent: channel, Channel: channel);
}
