using System.Collections.Concurrent;
using System.Security.Claims;

using Consultologist.ZoomApp.Panel;

using Microsoft.AspNetCore.Authentication.Cookies;

namespace Consultologist.ZoomApp.Generation;

/// <summary>
/// A clinician's request to generate a consult from a meeting whose transcript Zoom
/// hasn't made yet (#18). Kept with the claims needed to start the consult as the
/// clinician later, when they're no longer in the panel. <see cref="Status"/> is one
/// of <see cref="Waiting"/>, <see cref="Started"/>, <see cref="Failed"/>, <see cref="Expired"/>.
/// </summary>
public sealed record PendingGeneration(
    string ClinicianId,
    string MeetingUuid,
    DateTimeOffset RequestedAtUtc,
    IReadOnlyList<PanelClaim> Claims,
    string Status,
    string? Reason = null,
    string? JobId = null)
{
    public const string Waiting = "waiting";
    public const string Started = "started";
    public const string Failed = "failed";
    public const string Expired = "expired";

    /// <summary>Why a request failed: no personal detail, only what to do.</summary>
    public const string ReasonSignInAgain = "sign-in-again";
    public const string ReasonZoomNotConnected = "zoom-not-connected";
    public const string ReasonNeedsWebApp = "needs-web-app";

    /// <summary>The clinician, as the engine call needs them (the MSAL account keys included).</summary>
    public ClaimsPrincipal ToPrincipal() =>
        new(new ClaimsIdentity(
            Claims.Select(c => new Claim(c.Type, c.Value)),
            CookieAuthenticationDefaults.AuthenticationScheme, "name", ClaimTypes.Role));
}

/// <summary>The pending generation requests, one per clinician and meeting.</summary>
public interface IPendingGenerations
{
    Task SetAsync(PendingGeneration request, CancellationToken ct = default);
    Task<PendingGeneration?> GetAsync(string clinicianId, string meetingUuid, CancellationToken ct = default);
    Task<IReadOnlyList<PendingGeneration>> ListWaitingAsync(CancellationToken ct = default);
}

public sealed class InMemoryPendingGenerations : IPendingGenerations
{
    private readonly ConcurrentDictionary<(string, string), PendingGeneration> _requests = new();

    public Task SetAsync(PendingGeneration request, CancellationToken ct = default)
    {
        _requests[(request.ClinicianId, request.MeetingUuid)] = request;
        return Task.CompletedTask;
    }

    public Task<PendingGeneration?> GetAsync(string clinicianId, string meetingUuid, CancellationToken ct = default) =>
        Task.FromResult(_requests.TryGetValue((clinicianId, meetingUuid), out var r) ? r : null);

    public Task<IReadOnlyList<PendingGeneration>> ListWaitingAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<PendingGeneration>>(
            _requests.Values.Where(r => r.Status == PendingGeneration.Waiting).ToArray());
}
