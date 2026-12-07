using Azure.Data.Tables;
using Azure.Identity;

using Consultologist.ZoomApp.Core.Zoom;
using Consultologist.ZoomApp.Storage;
using Consultologist.ZoomApp.Zoom;

using Microsoft.AspNetCore.DataProtection;

namespace Consultologist.ZoomApp.Approvals;

/// <summary>
/// The operator's command line: approve, reject and withdraw the requests a refused
/// Zoom connection leaves. It runs on the operator's machine with their own az
/// sign-in against the app's table storage; the app has no web endpoint for it.
/// <code>
/// dotnet run --project src/Consultologist.ZoomApp -- operator --table-uri https://&lt;account&gt;.table.core.windows.net list
/// … operator --table-uri … approve ABCD-EFGH
/// … operator --table-uri … reject ABCD-EFGH
/// … operator --table-uri … withdraw ABCD-EFGH
/// </code>
/// </summary>
public static class OperatorCommand
{
    public const string Usage =
        "Usage: operator [--table-uri <https://account.table.core.windows.net>] list | approve <reference> | reject <reference> | withdraw <reference>\n" +
        "The table URI may also come from Storage__TableServiceUri. Runs as your az sign-in.";

    /// <summary>The entry point from <c>Program</c>: wires the table stores to the operator's az sign-in.</summary>
    public static async Task<int> RunFromCommandLineAsync(string[] args, TextWriter output)
    {
        var rest = new List<string>(args);
        var tableUri = Environment.GetEnvironmentVariable("Storage__TableServiceUri");
        var at = rest.IndexOf("--table-uri");
        if (at >= 0 && at + 1 < rest.Count)
        {
            tableUri = rest[at + 1];
            rest.RemoveRange(at, 2);
        }

        if (string.IsNullOrWhiteSpace(tableUri))
        {
            await output.WriteLineAsync(Usage).ConfigureAwait(false);
            return 2;
        }

        var service = new TableServiceClient(new Uri(tableUri), new AzureCliCredential());
        var approvals = new ZoomApprovals(new TableApprovalRows(service));
        // Deleting tokens never decrypts them, so a throwaway key ring is enough here.
        var tokens = new TableClinicianZoomTokens(service, new EphemeralDataProtectionProvider());
        return await RunAsync(rest.ToArray(), approvals, tokens, output).ConfigureAwait(false);
    }

    public static async Task<int> RunAsync(string[] args, ZoomApprovals approvals, IClinicianZoomTokens tokens, TextWriter output, CancellationToken ct = default)
    {
        switch (args)
        {
            case ["list"]:
                await ListAsync(approvals, output, ct).ConfigureAwait(false);
                return 0;

            case ["approve", var reference]:
            {
                var result = await approvals.ApproveAsync(reference, ct).ConfigureAwait(false);
                if (result is null)
                {
                    await output.WriteLineAsync($"No pending request {reference}.").ConfigureAwait(false);
                    return 1;
                }

                await output.WriteLineAsync($"Approved {result.Approved.Reference}: {Describe(result.Approved)}.").ConfigureAwait(false);
                if (result.Replaced is { } replaced)
                {
                    // The organisation is now paired with another Zoom account: the tokens the old pairing let in go.
                    var gone = await tokens.DeleteGrantedAsync(ZoomAccountGate.ByOrganisationPairing, replaced.TenantId, ct: ct).ConfigureAwait(false);
                    await output.WriteLineAsync($"It replaces {replaced.Reference} (Zoom account {replaced.ZoomAccountId}); deleted {gone} stored Zoom token(s) that one allowed.").ConfigureAwait(false);
                }

                await output.WriteLineAsync("The clinician can now connect Zoom again.").ConfigureAwait(false);
                return 0;
            }

            case ["reject", var reference]:
            {
                var removed = await approvals.RejectAsync(reference, ct).ConfigureAwait(false);
                await output.WriteLineAsync(removed ? $"Rejected {reference}; nothing was approved." : $"No pending request {reference}.").ConfigureAwait(false);
                return removed ? 0 : 1;
            }

            case ["withdraw", var reference]:
            {
                var withdrawn = await approvals.WithdrawAsync(reference, ct).ConfigureAwait(false);
                if (withdrawn is null)
                {
                    await output.WriteLineAsync($"No approval {reference}.").ConfigureAwait(false);
                    return 1;
                }

                var gone = withdrawn.Kind == ConnectRequestKind.OrganisationPairing
                    ? await tokens.DeleteGrantedAsync(ZoomAccountGate.ByOrganisationPairing, withdrawn.TenantId, ct: ct).ConfigureAwait(false)
                    : await tokens.DeleteGrantedAsync(ZoomAccountGate.ByException, withdrawn.TenantId, withdrawn.ClinicianId, ct).ConfigureAwait(false);
                await output.WriteLineAsync($"Withdrew {withdrawn.Reference}: {Describe(withdrawn)}. Deleted {gone} stored Zoom token(s) it allowed.").ConfigureAwait(false);
                return 0;
            }

            default:
                await output.WriteLineAsync(Usage).ConfigureAwait(false);
                return 2;
        }
    }

    private static async Task ListAsync(ZoomApprovals approvals, TextWriter output, CancellationToken ct)
    {
        var pending = await approvals.PendingAsync(ct).ConfigureAwait(false);
        await output.WriteLineAsync($"Pending requests ({pending.Count}):").ConfigureAwait(false);
        foreach (var r in pending)
        {
            await output.WriteLineAsync($"  {r.Reference}  {r.RequestedAtUtc:yyyy-MM-dd HH:mm}Z  {Kind(r.Kind)}  {r.Email}  tenant {r.TenantId}  Zoom account {r.ZoomAccountId}").ConfigureAwait(false);
        }

        var approved = await approvals.ApprovedAsync(ct).ConfigureAwait(false);
        await output.WriteLineAsync($"Approved ({approved.Count}):").ConfigureAwait(false);
        foreach (var a in approved)
        {
            await output.WriteLineAsync($"  {a.Reference}  {a.ApprovedAtUtc:yyyy-MM-dd HH:mm}Z  {Describe(a)}").ConfigureAwait(false);
        }
    }

    private static string Kind(ConnectRequestKind kind) => kind == ConnectRequestKind.OrganisationPairing
        ? "pair organisation"
        : "work-Microsoft exception";

    private static string Describe(ZoomApproval a) => a.Kind == ConnectRequestKind.OrganisationPairing
        ? $"organisation (tenant {a.TenantId}) paired with Zoom account {a.ZoomAccountId}, requested by {a.Email}"
        : $"{a.Email} may connect Zoom account {a.ZoomAccountId} with a work Microsoft sign-in";
}
