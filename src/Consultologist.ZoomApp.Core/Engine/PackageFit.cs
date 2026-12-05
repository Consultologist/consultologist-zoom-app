namespace Consultologist.ZoomApp.Core.Engine;

/// <summary>
/// Whether the app can run the pinned package (<c>GET WorkflowPackages/Current</c>)
/// with the meeting transcript alone. The app fills one declared slot, the
/// transcript slot, and renders no other input; so a package it can't fill is one
/// that lacks the slot, puts it on a channel a transcript isn't (31's
/// <see cref="WorkflowPackageInputResponse.Channel"/>), or declares any other
/// required input. For such a package the app doesn't start a job and sends the
/// clinician to the web app with <see cref="NeedsWebApp"/> (the engine's 31 design,
/// part 09 § 4.4). Optional inputs are left unset, which the engine reads as null:
/// at 31 that is how an optional boolean (a 30 per-run macro choice) keeps its
/// default. Macros are never offered, so the engine applies their defaults at 30,
/// and a 31 package sends none.
/// </summary>
/// <remarks>
/// A missing required input and an undeclared slot are refused by the engine at job
/// start too, so at 30 the check never blocks a job the engine would run; it only
/// stops the app fetching a transcript for a job that can't start, and tells the
/// clinician where to go instead. The channel test reads a member that is null
/// below 31, so it changes nothing at 30.
/// </remarks>
public sealed record PackageFit(bool CanRun, IReadOnlyList<string> Unfillable)
{
    /// <summary>The sentence shown, with a link to <see cref="WebApp"/>, for a package the app can't fill.</summary>
    public const string NeedsWebApp = "This workflow needs the web app";

    /// <summary>The web app, where every input can be filled.</summary>
    public static readonly Uri WebApp = new("https://app.consultologist.ai/");

    private const string TranscriptChannel = "transcript";

    /// <summary>The fit of <paramref name="package"/> for a transcript sent into <paramref name="transcriptSlot"/>.</summary>
    public static PackageFit For(WorkflowPackageResponse package, string transcriptSlot)
    {
        ArgumentNullException.ThrowIfNull(package);

        // No declared inputs: the v5/v6 frozen single-draft convention, as today.
        if (package.Inputs is not { } inputs)
        {
            return new PackageFit(true, []);
        }

        var unfillable = new List<string>();
        var slot = inputs.FirstOrDefault(input => string.Equals(input.Id, transcriptSlot, StringComparison.Ordinal));
        if (slot is null || (slot.Channel is { } channel && !string.Equals(channel, TranscriptChannel, StringComparison.Ordinal)))
        {
            unfillable.Add(transcriptSlot);
        }

        unfillable.AddRange(inputs
            .Where(input => input.Required && !string.Equals(input.Id, transcriptSlot, StringComparison.Ordinal))
            .Select(input => input.Id));

        return new PackageFit(unfillable.Count == 0, unfillable);
    }
}
