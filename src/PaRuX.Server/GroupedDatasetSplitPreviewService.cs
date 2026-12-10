using Microsoft.AspNetCore.Mvc;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal sealed class GroupedDatasetSplitPreviewService
{
    private readonly Func<string, CancellationToken, Task<byte[]>> _readSnapshot;
    private int _active;

    public GroupedDatasetSplitPreviewService() : this(LocalExactDatasetRead.SnapshotAsync) { }

    internal GroupedDatasetSplitPreviewService(Func<string, CancellationToken, Task<byte[]>> readSnapshot) =>
        _readSnapshot = readSnapshot;

    internal async Task<GroupedDatasetSplitPreview?> PreviewAsync(GroupedDatasetSplitRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Preserve exact user-admitted settings while the single bounded source read runs.
        var snapshotRequest = new GroupedDatasetSplitRequest
        {
            SourcePath = request.SourcePath, GroupColumn = request.GroupColumn, Seed = request.Seed,
            TrainBasisPoints = request.TrainBasisPoints, ValidationBasisPoints = request.ValidationBasisPoints
        };
        if (!LocalExactDatasetRead.IsSupportedPathShape(snapshotRequest.SourcePath))
            throw new InvalidDataException("Choose an ordinary local JSONL or NDJSON file.");
        GroupedDatasetSplitPlanner.ValidateOptions(snapshotRequest.GroupColumn, snapshotRequest.TrainBasisPoints,
            snapshotRequest.ValidationBasisPoints);
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0) return null;
        try
        {
            byte[] snapshot = await _readSnapshot(snapshotRequest.SourcePath, ct).ConfigureAwait(false);
            return GroupedDatasetSplitPlanner.Prepare(snapshot, snapshotRequest, ct).Preview;
        }
        finally { Volatile.Write(ref _active, 0); }
    }
}

internal static class GroupedDatasetSplitPreviewEndpoints
{
    internal const string PreviewRoute = "/api/v1/datasets/grouped-split/preview";

    internal static void Map(WebApplication app) =>
        app.MapPost(PreviewRoute, async (GroupedDatasetSplitRequest request, GroupedDatasetSplitPreviewService preview,
            LocalRuntimeService runtime, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (runtime.GamingMode) return Results.Conflict(new { error = "Dataset preview is disabled during Gaming." });
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, runtime.GamingCancellationToken);
            try
            {
                GroupedDatasetSplitPreview? result = await preview.PreviewAsync(request, linked.Token);
                linked.Token.ThrowIfCancellationRequested();
                return result is null ? Results.Conflict(new { error = "Another grouped split preview is already active." })
                    : Results.Ok(result);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return Results.StatusCode(499); }
            catch (OperationCanceledException) { return Results.Conflict(new { error = "Gaming interrupted the dataset preview." }); }
            catch (PlatformNotSupportedException) { return Results.Conflict(new { error = "Exact local dataset preview requires Windows." }); }
            catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { return Results.BadRequest(new { error = "The selected local dataset could not be read exactly." }); }
        }).RequireDesktopOwner().WithMetadata(new RequestSizeLimitAttribute(8192));
}
