using Azure;
using Azure.Data.Tables;

using Consultologist.ZoomApp.Core.Storage;
using Consultologist.ZoomApp.Zoom;

using Microsoft.AspNetCore.DataProtection;

namespace Consultologist.ZoomApp.Storage;

/// <summary>
/// A durable per-clinician Zoom-token store on Azure Table storage, encrypted at
/// rest (Data Protection). One entity per clinician; the token set is never stored
/// in the clear. Beside it, in the clear, the grant that allowed it (tenant and
/// how), so withdrawing an approval can find and delete the tokens it let in.
/// Identity-only auth (the injected <see cref="TableServiceClient"/> carries a
/// managed identity, or the operator's az sign-in; no shared keys).
/// </summary>
public sealed class TableClinicianZoomTokens : IClinicianZoomTokens
{
    private const string TableName = "ZoomTokens";
    private const string Partition = "tokens";

    private readonly TableClient _table;
    private readonly IDataProtector _protector;

    public TableClinicianZoomTokens(TableServiceClient service, IDataProtectionProvider provider)
    {
        _table = service.GetTableClient(TableName);
        _table.CreateIfNotExists();
        _protector = provider.CreateProtector("Consultologist.ZoomApp.ZoomToken.v1");
    }

    public async Task StoreAsync(string clinicianId, ZoomTokenSet tokens, ZoomTokenGrant grant, CancellationToken ct = default)
    {
        var entity = new TableEntity(Partition, TableKeys.Encode(clinicianId))
        {
            ["Protected"] = ProtectedTokenCodec.Encode(_protector, tokens),
            ["TenantId"] = grant.TenantId,
            ["AllowedBy"] = grant.AllowedBy,
        };
        await _table.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct).ConfigureAwait(false);
    }

    public async Task StoreAsync(string clinicianId, ZoomTokenSet tokens, CancellationToken ct = default)
    {
        // Merge: a refresh replaces the tokens and leaves the grant as it was.
        var entity = new TableEntity(Partition, TableKeys.Encode(clinicianId))
        {
            ["Protected"] = ProtectedTokenCodec.Encode(_protector, tokens),
        };
        await _table.UpsertEntityAsync(entity, TableUpdateMode.Merge, ct).ConfigureAwait(false);
    }

    public async Task<ZoomTokenSet?> GetAsync(string clinicianId, CancellationToken ct = default)
    {
        var entity = await GetEntityAsync(clinicianId, ct).ConfigureAwait(false);
        return entity is not null && entity.TryGetValue("Protected", out var value) && value is string s
            ? ProtectedTokenCodec.Decode(_protector, s)
            : null;
    }

    public async Task<ZoomTokenGrant?> GetGrantAsync(string clinicianId, CancellationToken ct = default)
    {
        var entity = await GetEntityAsync(clinicianId, ct).ConfigureAwait(false);
        return entity is not null && entity.GetString("TenantId") is { } tenant && entity.GetString("AllowedBy") is { } by
            ? new ZoomTokenGrant(tenant, by)
            : null;
    }

    public async Task<int> DeleteGrantedAsync(string allowedBy, string tenantId, string? clinicianId = null, CancellationToken ct = default)
    {
        var filter = TableClient.CreateQueryFilter($"PartitionKey eq {Partition} and TenantId eq {tenantId} and AllowedBy eq {allowedBy}");
        if (clinicianId is not null)
        {
            filter += " and " + TableClient.CreateQueryFilter($"RowKey eq {TableKeys.Encode(clinicianId)}");
        }

        var deleted = 0;
        await foreach (var entity in _table.QueryAsync<TableEntity>(filter, select: new[] { "PartitionKey", "RowKey" }, cancellationToken: ct).ConfigureAwait(false))
        {
            await _table.DeleteEntityAsync(entity.PartitionKey, entity.RowKey, ETag.All, ct).ConfigureAwait(false);
            deleted++;
        }

        return deleted;
    }

    private async Task<TableEntity?> GetEntityAsync(string clinicianId, CancellationToken ct)
    {
        var response = await _table.GetEntityIfExistsAsync<TableEntity>(Partition, TableKeys.Encode(clinicianId), cancellationToken: ct).ConfigureAwait(false);
        return response.HasValue ? response.Value : null;
    }
}
