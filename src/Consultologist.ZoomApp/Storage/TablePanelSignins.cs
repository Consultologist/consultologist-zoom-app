using System.Text.Json;

using Azure;
using Azure.Data.Tables;

using Consultologist.ZoomApp.Core.Storage;
using Consultologist.ZoomApp.Panel;

using Microsoft.AspNetCore.DataProtection;

namespace Consultologist.ZoomApp.Storage;

/// <summary>
/// The panel sign-ins on Azure Table storage, one entity per Zoom user, the claims
/// encrypted at rest (Data Protection) like the Zoom tokens. Identity-only auth.
/// </summary>
public sealed class TablePanelSignins : IPanelSignins
{
    private const string TableName = "ZoomPanelSignins";
    private const string Partition = "panel";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly TableClient _table;
    private readonly IDataProtector _protector;

    public TablePanelSignins(TableServiceClient service, IDataProtectionProvider provider)
    {
        _table = service.GetTableClient(TableName);
        _table.CreateIfNotExists();
        _protector = provider.CreateProtector("Consultologist.ZoomApp.PanelSignin.v1");
    }

    public async Task SetAsync(string zoomUserId, PanelSignin signin, CancellationToken ct = default)
    {
        var entity = new TableEntity(Partition, TableKeys.Encode(zoomUserId))
        {
            ["Protected"] = Convert.ToBase64String(_protector.Protect(JsonSerializer.SerializeToUtf8Bytes(signin, Json))),
        };
        await _table.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct).ConfigureAwait(false);
    }

    public async Task<PanelSignin?> FindAsync(string zoomUserId, CancellationToken ct = default)
    {
        try
        {
            var entity = await _table.GetEntityAsync<TableEntity>(Partition, TableKeys.Encode(zoomUserId), cancellationToken: ct).ConfigureAwait(false);
            return entity.Value.GetString("Protected") is { } value
                ? JsonSerializer.Deserialize<PanelSignin>(_protector.Unprotect(Convert.FromBase64String(value)), Json)
                : null;
        }
        catch (RequestFailedException e) when (e.Status == 404)
        {
            return null;
        }
    }

    public async Task RemoveAsync(string zoomUserId, CancellationToken ct = default)
    {
        try
        {
            await _table.DeleteEntityAsync(Partition, TableKeys.Encode(zoomUserId), cancellationToken: ct).ConfigureAwait(false);
        }
        catch (RequestFailedException e) when (e.Status == 404)
        {
        }
    }
}
