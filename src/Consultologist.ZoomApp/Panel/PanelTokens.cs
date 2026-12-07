using System.Security.Cryptography;
using System.Text.Json;

using Microsoft.AspNetCore.DataProtection;

namespace Consultologist.ZoomApp.Panel;

/// <summary>What a panel token says: which Zoom user's open it was issued for, the
/// meeting Zoom verified for that open, and when it stops being honoured.</summary>
public sealed record PanelTokenPayload(string Uid, string? Mid, DateTimeOffset ExpiresAtUtc);

/// <summary>
/// The panel's sign-in, delivered in the page instead of a cookie (#25). Zoom's panel
/// browser doesn't keep the app's cookies (#20), so on a signed-in open the Home-URL
/// page carries this token in a meta tag and the panel's script sends it on every
/// /api call (<see cref="Header"/>). Encrypted and authenticated with Data
/// Protection, so it can't be read or forged outside the app; it holds no clinical
/// or personal detail beyond the Zoom user and meeting IDs.
/// </summary>
public sealed class PanelTokens(IDataProtectionProvider provider)
{
    /// <summary>The request header the panel sends the token in.</summary>
    public const string Header = "X-Consultologist-Panel";

    /// <summary>The longest a token is honoured, within the link's 36 hours.</summary>
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(12);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IDataProtector _protector = provider.CreateProtector("Consultologist.ZoomApp.PanelToken.v1");

    public string Issue(PanelTokenPayload payload) =>
        Convert.ToBase64String(_protector.Protect(JsonSerializer.SerializeToUtf8Bytes(payload, Json)))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    /// <summary>The payload of a genuine token that hasn't expired, or null.</summary>
    public PanelTokenPayload? Read(string? token, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        try
        {
            var b64 = token.Replace('-', '+').Replace('_', '/');
            b64 += new string('=', (4 - b64.Length % 4) % 4);
            var payload = JsonSerializer.Deserialize<PanelTokenPayload>(_protector.Unprotect(Convert.FromBase64String(b64)), Json);
            return payload is not null && !string.IsNullOrWhiteSpace(payload.Uid) && now < payload.ExpiresAtUtc ? payload : null;
        }
        catch (Exception e) when (e is FormatException or CryptographicException or JsonException)
        {
            return null;
        }
    }
}
