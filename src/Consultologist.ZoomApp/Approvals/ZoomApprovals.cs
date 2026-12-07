using System.Collections.Concurrent;
using System.Security.Cryptography;

using Consultologist.ZoomApp.Core.Storage;
using Consultologist.ZoomApp.Core.Zoom;

namespace Consultologist.ZoomApp.Approvals;

/// <summary>A refused connection an operator could approve. The clinician quotes <see cref="Reference"/> to support.</summary>
public sealed record ConnectRequest(
    string Reference, ConnectRequestKind Kind, string ClinicianId, string TenantId,
    string ZoomAccountId, string? Email, DateTimeOffset RequestedAtUtc);

/// <summary>
/// An operator's approval: a pairing (<see cref="ConnectRequestKind.OrganisationPairing"/>,
/// keyed by tenant) or a per-clinician exception (<see cref="ConnectRequestKind.WorkMicrosoftException"/>,
/// keyed by clinician). It keeps the reference of the request it came from, which is
/// also how the operator withdraws it.
/// </summary>
public sealed record ZoomApproval(
    string Reference, ConnectRequestKind Kind, string ClinicianId, string TenantId,
    string ZoomAccountId, string? Email, DateTimeOffset ApprovedAtUtc);

/// <summary>The approval made, and the one it replaced (a tenant re-paired with another Zoom account).</summary>
public sealed record ApproveResult(ZoomApproval Approved, ZoomApproval? Replaced);

/// <summary>
/// The operator-approved pairings and exceptions, and the pending requests for them.
/// One table, three partitions: <c>request</c> (row = reference), <c>pairing</c>
/// (row = tenant) and <c>exception</c> (row = clinician). Ids and an email only,
/// never meeting content.
/// </summary>
public sealed class ZoomApprovals(IApprovalRows rows, TimeProvider? clock = null)
{
    private const string Requests = "request";
    private const string Pairings = "pairing";
    private const string Exceptions = "exception";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>What has been approved that bears on this clinician.</summary>
    public async Task<ZoomApprovalsFor> ForAsync(string tenantId, string clinicianId, CancellationToken ct = default)
    {
        var pairing = await rows.GetAsync(Pairings, TableKeys.Encode(tenantId), ct).ConfigureAwait(false);
        var exception = await rows.GetAsync(Exceptions, TableKeys.Encode(clinicianId), ct).ConfigureAwait(false);
        return new ZoomApprovalsFor(pairing?.Get("ZoomAccountId"), exception?.Get("ZoomAccountId"));
    }

    /// <summary>Record a refused connection and return its reference. A repeat of the same request keeps its reference.</summary>
    public async Task<string> RequestAsync(
        ConnectRequestKind kind, string clinicianId, string tenantId, string zoomAccountId, string? email, CancellationToken ct = default)
    {
        var existing = (await PendingAsync(ct).ConfigureAwait(false)).FirstOrDefault(r =>
            r.Kind == kind && r.ClinicianId == clinicianId && r.TenantId == tenantId && r.ZoomAccountId == zoomAccountId);
        if (existing is not null)
        {
            return existing.Reference;
        }

        var request = new ConnectRequest(NewReference(), kind, clinicianId, tenantId, zoomAccountId, email, _clock.GetUtcNow());
        await rows.UpsertAsync(Requests, request.Reference, ToRow(request.Reference, kind, clinicianId, tenantId, zoomAccountId, email, request.RequestedAtUtc), ct)
            .ConfigureAwait(false);
        return request.Reference;
    }

    public async Task<IReadOnlyList<ConnectRequest>> PendingAsync(CancellationToken ct = default) =>
        (await rows.ListAsync(Requests, ct).ConfigureAwait(false))
            .Select(r => new ConnectRequest(r.Get("Reference")!, Kind(r), r.Get("ClinicianId")!, r.Get("TenantId")!,
                r.Get("ZoomAccountId")!, r.Get("Email"), When(r)))
            .OrderBy(r => r.RequestedAtUtc)
            .ToList();

    public async Task<IReadOnlyList<ZoomApproval>> ApprovedAsync(CancellationToken ct = default)
    {
        var all = new List<ZoomApproval>();
        foreach (var partition in new[] { Pairings, Exceptions })
        {
            all.AddRange((await rows.ListAsync(partition, ct).ConfigureAwait(false)).Select(ToApproval));
        }

        return all.OrderBy(a => a.ApprovedAtUtc).ToList();
    }

    /// <summary>Approve a pending request. Null when there is no request with that reference.</summary>
    public async Task<ApproveResult?> ApproveAsync(string reference, CancellationToken ct = default)
    {
        reference = Normalise(reference);
        var request = (await PendingAsync(ct).ConfigureAwait(false)).FirstOrDefault(r => r.Reference == reference);
        if (request is null)
        {
            return null;
        }

        var (partition, key) = Where(request.Kind, request.TenantId, request.ClinicianId);
        var before = await rows.GetAsync(partition, key, ct).ConfigureAwait(false);
        var replaced = before is null ? null : ToApproval(before);

        var approved = new ZoomApproval(request.Reference, request.Kind, request.ClinicianId, request.TenantId,
            request.ZoomAccountId, request.Email, _clock.GetUtcNow());
        await rows.UpsertAsync(partition, key, ToRow(approved.Reference, approved.Kind, approved.ClinicianId, approved.TenantId,
            approved.ZoomAccountId, approved.Email, approved.ApprovedAtUtc), ct).ConfigureAwait(false);

        // The approval answers this request and every other pending one it now satisfies.
        foreach (var pending in await PendingAsync(ct).ConfigureAwait(false))
        {
            var satisfied = pending.Reference == request.Reference
                || (pending.Kind == request.Kind && pending.ZoomAccountId == request.ZoomAccountId
                    && (request.Kind == ConnectRequestKind.OrganisationPairing
                        ? pending.TenantId == request.TenantId
                        : pending.ClinicianId == request.ClinicianId));
            if (satisfied)
            {
                await rows.DeleteAsync(Requests, pending.Reference, ct).ConfigureAwait(false);
            }
        }

        return new ApproveResult(approved, replaced is { } r && r.ZoomAccountId != approved.ZoomAccountId ? r : null);
    }

    /// <summary>Remove a pending request without approving it. False when there is none.</summary>
    public async Task<bool> RejectAsync(string reference, CancellationToken ct = default)
    {
        reference = Normalise(reference);
        if (await rows.GetAsync(Requests, reference, ct).ConfigureAwait(false) is null)
        {
            return false;
        }

        await rows.DeleteAsync(Requests, reference, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Remove the approval made from this reference. Null when there is none.</summary>
    public async Task<ZoomApproval?> WithdrawAsync(string reference, CancellationToken ct = default)
    {
        reference = Normalise(reference);
        var approval = (await ApprovedAsync(ct).ConfigureAwait(false)).FirstOrDefault(a => a.Reference == reference);
        if (approval is null)
        {
            return null;
        }

        var (partition, key) = Where(approval.Kind, approval.TenantId, approval.ClinicianId);
        await rows.DeleteAsync(partition, key, ct).ConfigureAwait(false);
        return approval;
    }

    private static (string Partition, string Key) Where(ConnectRequestKind kind, string tenantId, string clinicianId) =>
        kind == ConnectRequestKind.OrganisationPairing
            ? (Pairings, TableKeys.Encode(tenantId))
            : (Exceptions, TableKeys.Encode(clinicianId));

    private static ZoomApproval ToApproval(IReadOnlyDictionary<string, string?> r) =>
        new(r.Get("Reference")!, Kind(r), r.Get("ClinicianId")!, r.Get("TenantId")!, r.Get("ZoomAccountId")!, r.Get("Email"), When(r));

    private static Dictionary<string, string?> ToRow(
        string reference, ConnectRequestKind kind, string clinicianId, string tenantId, string zoomAccountId, string? email, DateTimeOffset at) => new()
    {
        ["Reference"] = reference,
        ["Kind"] = kind.ToString(),
        ["ClinicianId"] = clinicianId,
        ["TenantId"] = tenantId,
        ["ZoomAccountId"] = zoomAccountId,
        ["Email"] = email,
        ["AtUtc"] = at.ToString("O"),
    };

    private static ConnectRequestKind Kind(IReadOnlyDictionary<string, string?> r) => Enum.Parse<ConnectRequestKind>(r.Get("Kind")!);

    private static DateTimeOffset When(IReadOnlyDictionary<string, string?> r) => DateTimeOffset.Parse(r.Get("AtUtc")!, System.Globalization.CultureInfo.InvariantCulture);

    // Eight characters, no look-alikes (0/O, 1/I/L, U), shown as XXXX-XXXX.
    private const string Alphabet = "ABCDEFGHJKMNPQRSTVWXYZ23456789";

    private static string NewReference()
    {
        Span<char> chars = stackalloc char[9];
        for (var i = 0; i < 9; i++)
        {
            chars[i] = i == 4 ? '-' : Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }

        return new string(chars);
    }

    private static string Normalise(string reference)
    {
        var bare = new string(reference.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        return bare.Length == 8 ? $"{bare[..4]}-{bare[4..]}" : reference.Trim().ToUpperInvariant();
    }
}

/// <summary>The rows behind <see cref="ZoomApprovals"/>: string-valued, keyed by partition and row.</summary>
public interface IApprovalRows
{
    Task<IReadOnlyDictionary<string, string?>?> GetAsync(string partition, string row, CancellationToken ct = default);

    Task<IReadOnlyList<IReadOnlyDictionary<string, string?>>> ListAsync(string partition, CancellationToken ct = default);

    Task UpsertAsync(string partition, string row, IReadOnlyDictionary<string, string?> values, CancellationToken ct = default);

    Task DeleteAsync(string partition, string row, CancellationToken ct = default);
}

/// <summary>In-memory <see cref="IApprovalRows"/>: local/dev/test; lost on restart.</summary>
public sealed class InMemoryApprovalRows : IApprovalRows
{
    private readonly ConcurrentDictionary<(string, string), IReadOnlyDictionary<string, string?>> _rows = new();

    public Task<IReadOnlyDictionary<string, string?>?> GetAsync(string partition, string row, CancellationToken ct = default) =>
        Task.FromResult(_rows.TryGetValue((partition, row), out var v) ? v : null);

    public Task<IReadOnlyList<IReadOnlyDictionary<string, string?>>> ListAsync(string partition, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, string?>>>(
            _rows.Where(kv => kv.Key.Item1 == partition).Select(kv => kv.Value).ToList());

    public Task UpsertAsync(string partition, string row, IReadOnlyDictionary<string, string?> values, CancellationToken ct = default)
    {
        _rows[(partition, row)] = new Dictionary<string, string?>(values);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string partition, string row, CancellationToken ct = default)
    {
        _rows.TryRemove((partition, row), out _);
        return Task.CompletedTask;
    }
}

internal static class RowExtensions
{
    public static string? Get(this IReadOnlyDictionary<string, string?> row, string key) =>
        row.TryGetValue(key, out var v) ? v : null;
}
