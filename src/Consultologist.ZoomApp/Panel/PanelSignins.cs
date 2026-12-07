using System.Collections.Concurrent;
using System.Security.Claims;

using Microsoft.AspNetCore.Authentication.Cookies;

namespace Consultologist.ZoomApp.Panel;

/// <summary>One claim of a clinician's Microsoft sign-in, as kept for the panel.</summary>
public sealed record PanelClaim(string Type, string Value);

/// <summary>
/// "This Zoom user is this clinician": recorded in the clinician's normal browser,
/// after a Microsoft sign-in and an approved Zoom connection, and used to sign the
/// Zoom panel in. Microsoft's sign-in page refuses to be framed, so the panel can't
/// sign in itself; when Zoom opens it, its encrypted X-Zoom-App-Context names the
/// Zoom user, and the panel is signed in with the claims kept here.
/// </summary>
/// <param name="LinkedAtUtc">When the browser sign-in made it; the panel's sign-in lasts <see cref="Lifetime"/> from then.</param>
public sealed record PanelSignin(string ClinicianId, IReadOnlyList<PanelClaim> Claims, DateTimeOffset LinkedAtUtc)
{
    /// <summary>
    /// How long a panel sign-in lasts after the browser sign-in that made it. Then
    /// the panel signs in through the browser again, where the organisation's
    /// Microsoft policies (MFA, devices, sign-in frequency) apply afresh. Counted
    /// from the browser sign-in, not each open: every open re-signs in.
    /// </summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(36);

    public DateTimeOffset ExpiresAtUtc => LinkedAtUtc + Lifetime;

    public bool IsExpired(DateTimeOffset now) => now >= ExpiresAtUtc;

    // What the panel's sign-in needs: who the clinician is (object and tenant IDs,
    // name, addresses), and the MSAL account keys (uid, utid) under which the
    // browser's sign-in left the engine token in the token cache.
    private static readonly HashSet<string> Kept = new(StringComparer.Ordinal)
    {
        "http://schemas.microsoft.com/identity/claims/objectidentifier", "oid",
        "http://schemas.microsoft.com/identity/claims/tenantid", "tid",
        "uid", "utid",
        "name", ClaimTypes.Name, ClaimTypes.NameIdentifier,
        "preferred_username", "email", ClaimTypes.Email, "upn", ClaimTypes.Upn,
    };

    public static PanelSignin From(string clinicianId, ClaimsPrincipal user, DateTimeOffset now) =>
        new(clinicianId, user.Claims.Where(c => Kept.Contains(c.Type)).Select(c => new PanelClaim(c.Type, c.Value)).ToArray(), now);

    /// <summary>The Zoom user a panel sign-in was made for. A browser sign-in has none.</summary>
    public const string ZoomUserClaim = "https://consultologist.ai/claims/zoom_uid";

    /// <summary>The panel's sign-in, bound to the Zoom user whose open made it.</summary>
    public ClaimsPrincipal ToPrincipal(string zoomUserId) =>
        new(new ClaimsIdentity(
            Claims.Select(c => new Claim(c.Type, c.Value)).Append(new Claim(ZoomUserClaim, zoomUserId)),
            CookieAuthenticationDefaults.AuthenticationScheme,
            "name",
            ClaimTypes.Role));

    /// <summary>
    /// True when <paramref name="user"/> is a panel sign-in made for a different Zoom
    /// user than the one whose open is current (<paramref name="openedBy"/>, from the
    /// verified app context), or when no open is current. A browser sign-in carries no
    /// Zoom user and is never refused here.
    /// </summary>
    public static bool IsForAnotherZoomUser(ClaimsPrincipal user, string? openedBy) =>
        user.FindFirst(ZoomUserClaim) is { } claim && !string.Equals(claim.Value, openedBy, StringComparison.Ordinal);
}

/// <summary>The panel sign-ins, keyed by the Zoom user ID (the context's <c>uid</c>).</summary>
public interface IPanelSignins
{
    Task SetAsync(string zoomUserId, PanelSignin signin, CancellationToken ct = default);
    Task<PanelSignin?> FindAsync(string zoomUserId, CancellationToken ct = default);
    Task RemoveAsync(string zoomUserId, CancellationToken ct = default);
}

public sealed class InMemoryPanelSignins : IPanelSignins
{
    private readonly ConcurrentDictionary<string, PanelSignin> _byZoomUser = new(StringComparer.Ordinal);

    public Task SetAsync(string zoomUserId, PanelSignin signin, CancellationToken ct = default)
    {
        _byZoomUser[zoomUserId] = signin;
        return Task.CompletedTask;
    }

    public Task<PanelSignin?> FindAsync(string zoomUserId, CancellationToken ct = default) =>
        Task.FromResult(_byZoomUser.TryGetValue(zoomUserId, out var s) ? s : null);

    public Task RemoveAsync(string zoomUserId, CancellationToken ct = default)
    {
        _byZoomUser.TryRemove(zoomUserId, out _);
        return Task.CompletedTask;
    }
}
