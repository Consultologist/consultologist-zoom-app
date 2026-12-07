using System.Text.Json;

using Azure;
using Azure.Data.Tables;

using Consultologist.ZoomApp.Core.Storage;
using Consultologist.ZoomApp.Generation;

using Microsoft.AspNetCore.DataProtection;

namespace Consultologist.ZoomApp.Storage;

/// <summary>
/// The pending generation requests on Azure Table storage: one entity per clinician
/// and meeting, the request (claims included) encrypted at rest with Data
/// Protection like the Zoom tokens, and only its status in the clear so the poller
/// can find the waiting ones. No transcript or consult text is stored here.
/// </summary>
public sealed class TablePendingGenerations : IPendingGenerations
{
    private const string TableName = "ZoomPendingGenerations";
    private const string Partition = "generation";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly TableClient _table;
    private readonly IDataProtector _protector;

    public TablePendingGenerations(TableServiceClient service, IDataProtectionProvider provider)
    {
        _table = service.GetTableClient(TableName);
        _table.CreateIfNotExists();
        _protector = provider.CreateProtector("Consultologist.ZoomApp.PendingGeneration.v1");
    }

    public async Task SetAsync(PendingGeneration request, CancellationToken ct = default)
    {
        var entity = new TableEntity(Partition, Key(request.ClinicianId, request.MeetingUuid))
        {
            ["Status"] = request.Status,
            ["Protected"] = Convert.ToBase64String(_protector.Protect(JsonSerializer.SerializeToUtf8Bytes(request, Json))),
        };
        await _table.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct).ConfigureAwait(false);
    }

    public async Task<PendingGeneration?> GetAsync(string clinicianId, string meetingUuid, CancellationToken ct = default)
    {
        try
        {
            var entity = await _table.GetEntityAsync<TableEntity>(Partition, Key(clinicianId, meetingUuid), cancellationToken: ct).ConfigureAwait(false);
            return Read(entity.Value);
        }
        catch (RequestFailedException e) when (e.Status == 404)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<PendingGeneration>> ListWaitingAsync(CancellationToken ct = default)
    {
        var filter = TableClient.CreateQueryFilter($"PartitionKey eq {Partition} and Status eq {PendingGeneration.Waiting}");
        var waiting = new List<PendingGeneration>();
        await foreach (var entity in _table.QueryAsync<TableEntity>(filter, cancellationToken: ct).ConfigureAwait(false))
        {
            if (Read(entity) is { } request)
            {
                waiting.Add(request);
            }
        }

        return waiting;
    }

    private PendingGeneration? Read(TableEntity entity) =>
        entity.GetString("Protected") is { } value
            ? JsonSerializer.Deserialize<PendingGeneration>(_protector.Unprotect(Convert.FromBase64String(value)), Json)
            : null;

    private static string Key(string clinicianId, string meetingUuid) => TableKeys.Encode(clinicianId + "\n" + meetingUuid);
}
