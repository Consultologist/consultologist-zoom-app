using Azure.Data.Tables;

using Consultologist.ZoomApp.Approvals;

namespace Consultologist.ZoomApp.Storage;

/// <summary>
/// <see cref="IApprovalRows"/> on Azure Table storage (table <c>ZoomApprovals</c>).
/// Identity-only auth: the injected <see cref="TableServiceClient"/> carries the
/// App Service's managed identity, or the operator's own az sign-in.
/// </summary>
public sealed class TableApprovalRows : IApprovalRows
{
    private const string TableName = "ZoomApprovals";
    private static readonly HashSet<string> SystemColumns = new(StringComparer.Ordinal)
    {
        "PartitionKey", "RowKey", "Timestamp", "odata.etag",
    };

    private readonly TableClient _table;

    public TableApprovalRows(TableServiceClient service)
    {
        _table = service.GetTableClient(TableName);
        _table.CreateIfNotExists();
    }

    public async Task<IReadOnlyDictionary<string, string?>?> GetAsync(string partition, string row, CancellationToken ct = default)
    {
        var response = await _table.GetEntityIfExistsAsync<TableEntity>(partition, row, cancellationToken: ct).ConfigureAwait(false);
        return response.HasValue ? Values(response.Value!) : null;
    }

    public async Task<IReadOnlyList<IReadOnlyDictionary<string, string?>>> ListAsync(string partition, CancellationToken ct = default)
    {
        var list = new List<IReadOnlyDictionary<string, string?>>();
        await foreach (var entity in _table.QueryAsync<TableEntity>(e => e.PartitionKey == partition, cancellationToken: ct).ConfigureAwait(false))
        {
            list.Add(Values(entity));
        }

        return list;
    }

    public async Task UpsertAsync(string partition, string row, IReadOnlyDictionary<string, string?> values, CancellationToken ct = default)
    {
        var entity = new TableEntity(partition, row);
        foreach (var (key, value) in values)
        {
            if (value is not null)
            {
                entity[key] = value;
            }
        }

        await _table.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string partition, string row, CancellationToken ct = default) =>
        await _table.DeleteEntityAsync(partition, row, cancellationToken: ct).ConfigureAwait(false);

    private static Dictionary<string, string?> Values(TableEntity entity) =>
        entity.Keys.Where(k => !SystemColumns.Contains(k))
            .ToDictionary(k => k, k => entity[k]?.ToString(), StringComparer.Ordinal);
}
