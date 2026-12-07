using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Options;

namespace Consultologist.ZoomApp.Zoom;

/// <summary>A clinician's Zoom user-OAuth tokens.</summary>
public sealed record ZoomTokenSet(string AccessToken, string? RefreshToken, DateTimeOffset ExpiresAtUtc);

/// <summary>What allowed a stored Zoom token: the clinician's tenant and the
/// <see cref="Consultologist.ZoomApp.Core.Zoom.ZoomAccountDecision.AllowedBy"/> value, so withdrawing
/// that approval can remove the tokens it let in.</summary>
public sealed record ZoomTokenGrant(string TenantId, string AllowedBy);

/// <summary>Where a clinician's Zoom tokens live, keyed by their Entra id. Async
/// so a durable, encrypted per-user store (Azure Table) can back it; the in-memory
/// default is for local/dev/test. Zoom tokens never reach the browser.</summary>
public interface IClinicianZoomTokens
{
    /// <summary>Store a newly connected account's tokens with what allowed them.</summary>
    Task StoreAsync(string clinicianId, ZoomTokenSet tokens, ZoomTokenGrant grant, CancellationToken ct = default);

    /// <summary>Replace the tokens (a refresh), keeping the stored grant.</summary>
    Task StoreAsync(string clinicianId, ZoomTokenSet tokens, CancellationToken ct = default);

    Task<ZoomTokenSet?> GetAsync(string clinicianId, CancellationToken ct = default);

    Task<ZoomTokenGrant?> GetGrantAsync(string clinicianId, CancellationToken ct = default);

    /// <summary>Delete the tokens a grant allowed: one clinician's, when <paramref name="clinicianId"/>
    /// is given, else every clinician's in <paramref name="tenantId"/>. Returns how many went.</summary>
    Task<int> DeleteGrantedAsync(string allowedBy, string tenantId, string? clinicianId = null, CancellationToken ct = default);
}

/// <summary>In-memory <see cref="IClinicianZoomTokens"/>: local/dev/test; lost on restart.</summary>
public sealed class InMemoryClinicianZoomTokens : IClinicianZoomTokens
{
    private readonly ConcurrentDictionary<string, (ZoomTokenSet Tokens, ZoomTokenGrant? Grant)> _tokens = new(StringComparer.Ordinal);

    public Task StoreAsync(string clinicianId, ZoomTokenSet tokens, ZoomTokenGrant grant, CancellationToken ct = default)
    {
        _tokens[clinicianId] = (tokens, grant);
        return Task.CompletedTask;
    }

    public Task StoreAsync(string clinicianId, ZoomTokenSet tokens, CancellationToken ct = default)
    {
        _tokens.AddOrUpdate(clinicianId, (tokens, null), (_, old) => (tokens, old.Grant));
        return Task.CompletedTask;
    }

    public Task<ZoomTokenSet?> GetAsync(string clinicianId, CancellationToken ct = default) =>
        Task.FromResult(_tokens.TryGetValue(clinicianId, out var t) ? t.Tokens : null);

    public Task<ZoomTokenGrant?> GetGrantAsync(string clinicianId, CancellationToken ct = default) =>
        Task.FromResult(_tokens.TryGetValue(clinicianId, out var t) ? t.Grant : null);

    public Task<int> DeleteGrantedAsync(string allowedBy, string tenantId, string? clinicianId = null, CancellationToken ct = default)
    {
        var doomed = _tokens.Where(kv => kv.Value.Grant is { } g && g.AllowedBy == allowedBy && g.TenantId == tenantId
                && (clinicianId is null || kv.Key == clinicianId))
            .Select(kv => kv.Key).ToList();
        foreach (var key in doomed)
        {
            _tokens.TryRemove(key, out _);
        }

        return Task.FromResult(doomed.Count);
    }
}

/// <summary>
/// Talks to Zoom as the clinician: the user-OAuth authorization-code exchange and
/// the cloud-recording read that yields the meeting's speaker-labeled VTT. This is
/// the only place the transcript bytes exist before they are handed to the engine;
/// they are never persisted and never sent to the browser.
/// </summary>
public sealed class ZoomClient(HttpClient http, IOptions<ZoomOptions> options)
{
    private readonly ZoomOptions _options = options.Value;

    /// <summary>The Zoom consent URL to send the clinician to (Leg 2 connect).</summary>
    public string BuildAuthorizeUrl(string state)
    {
        var query = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = _options.ClientId,
            ["redirect_uri"] = _options.RedirectUri,
            ["scope"] = string.Join(' ', _options.Scopes),
            ["state"] = state,
        };
        var q = string.Join('&', query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value ?? string.Empty)}"));
        return $"{_options.AuthorizeEndpoint}?{q}";
    }

    /// <summary>Exchange the authorization code for the clinician's Zoom tokens.</summary>
    public async Task<ZoomTokenSet> ExchangeCodeAsync(string code, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _options.TokenEndpoint);
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = _options.RedirectUri,
        });

        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var token = await response.Content.ReadFromJsonAsync<TokenResponse>(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Empty Zoom token response.");

        return new ZoomTokenSet(
            token.AccessToken,
            token.RefreshToken,
            DateTimeOffset.UtcNow.AddSeconds(token.ExpiresIn > 0 ? token.ExpiresIn : 3600));
    }

    /// <summary>Exchange the clinician's refresh token for a fresh token set. Zoom
    /// rotates refresh tokens, so the new one is kept (falling back to the old if
    /// Zoom omits it).</summary>
    public async Task<ZoomTokenSet> RefreshAsync(string refreshToken, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _options.TokenEndpoint);
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
        });

        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var token = await response.Content.ReadFromJsonAsync<TokenResponse>(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Empty Zoom token response.");

        return new ZoomTokenSet(
            token.AccessToken,
            token.RefreshToken ?? refreshToken,
            DateTimeOffset.UtcNow.AddSeconds(token.ExpiresIn > 0 ? token.ExpiresIn : 3600));
    }

    /// <summary>
    /// Where the meeting's audio transcript can be downloaded, or null when Zoom has
    /// none yet: no recording (Zoom answers 404), or the recording not yet processed.
    /// Only the audio transcript counts (<c>file_type</c> TRANSCRIPT, or
    /// <c>recording_type</c> audio_transcript); the closed-caption VTT is the live
    /// captions, not the transcript. Zoom double-encodes meeting UUIDs that start
    /// with '/' or contain '//'. Transcription is the clinic's Zoom feature; we run no STT.
    /// </summary>
    public async Task<string?> FindTranscriptAsync(string accessToken, string meetingUuid, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, new Uri(new Uri(_options.ApiBaseUrl), $"meetings/{EncodeMeetingId(meetingUuid)}/recordings"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null; // no recording for this meeting (yet)
        }

        response.EnsureSuccessStatusCode();
        var recordings = await response.Content.ReadFromJsonAsync<RecordingsResponse>(ct).ConfigureAwait(false);
        var transcript = recordings?.RecordingFiles?.FirstOrDefault(f =>
            string.Equals(f.FileType, "TRANSCRIPT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(f.RecordingType, "audio_transcript", StringComparison.OrdinalIgnoreCase));
        return transcript?.DownloadUrl is { Length: > 0 } url ? url : null;
    }

    /// <summary>Downloads a transcript found by <see cref="FindTranscriptAsync"/>.</summary>
    public async Task<string> DownloadTranscriptAsync(string accessToken, string downloadUrl, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The connected account as Zoom describes it (<c>GET users/me</c>, scope
    /// <c>user:read</c>): its email and how it signs in to Zoom.</summary>
    public async Task<Consultologist.ZoomApp.Core.Zoom.ZoomUser> GetUserAsync(string accessToken, CancellationToken ct = default)
    {
        var me = await SendAsync<UserResponse>(HttpMethod.Get, "users/me", accessToken, ct).ConfigureAwait(false);
        return new Consultologist.ZoomApp.Core.Zoom.ZoomUser(me?.Email, me?.LoginTypes ?? Array.Empty<int>(), me?.AccountId, me?.Id);
    }

    /// <summary>A deep link that reopens this app in the Zoom client
    /// (<c>POST zoomapp/deeplink</c>), or null when Zoom refuses. The panel is then
    /// signed in from the Zoom user in its encrypted app context, so the link carries
    /// nothing but where to open.</summary>
    public async Task<string?> CreateDeepLinkAsync(string accessToken, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(_options.ApiBaseUrl), "zoomapp/deeplink"))
        {
            Content = JsonContent.Create(new { action = "{\"url\":\"/\"}" }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var body = await response.Content.ReadFromJsonAsync<DeepLinkResponse>(ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(body?.Deeplink) ? null : body.Deeplink;
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string relativeUrl, string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(new Uri(_options.ApiBaseUrl), relativeUrl));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(ct).ConfigureAwait(false);
    }

    // A UUID with a leading '/' or an embedded '//' must be double URL-encoded.
    private static string EncodeMeetingId(string uuid) =>
        uuid.StartsWith('/') || uuid.Contains("//", StringComparison.Ordinal)
            ? Uri.EscapeDataString(Uri.EscapeDataString(uuid))
            : Uri.EscapeDataString(uuid);

    private sealed record DeepLinkResponse([property: JsonPropertyName("deeplink")] string? Deeplink);

    private sealed record UserResponse(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("email")] string? Email,
        [property: JsonPropertyName("login_types")] int[]? LoginTypes,
        [property: JsonPropertyName("account_id")] string? AccountId);

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);

    private sealed record RecordingsResponse(
        [property: JsonPropertyName("recording_files")] IReadOnlyList<RecordingFile>? RecordingFiles);

    private sealed record RecordingFile(
        [property: JsonPropertyName("file_type")] string? FileType,
        [property: JsonPropertyName("file_extension")] string? FileExtension,
        [property: JsonPropertyName("recording_type")] string? RecordingType,
        [property: JsonPropertyName("download_url")] string? DownloadUrl);
}
