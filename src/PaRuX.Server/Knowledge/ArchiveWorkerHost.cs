using PaRuX.Contracts;

namespace PaRuX.Server.Knowledge;

/// <summary>
/// Isolated --archive-worker entrypoint. Reads one PRXQ V1 request from stdin,
/// extracts 7z member text in-memory without touching disk or network, and writes
/// one PRXA V2 response to stdout.
/// </summary>
internal static class ArchiveWorkerHost
{
    internal static async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            CorporateNetworkGuard.ApplyIfCorporate();
            using Stream stdin = Console.OpenStandardInput();
            using Stream stdout = Console.OpenStandardOutput();
            await ArchiveWorkerSession.RunAsync(stdin, stdout, ProjectSevenZipAsync, cancellationToken)
                .ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 1;
        }
        catch (Exception)
        {
            return 1;
        }
    }

    private static ValueTask<ExtractedDocument> ProjectSevenZipAsync(
        ReadOnlyMemory<byte> archiveBytes,
        CancellationToken cancellationToken)
    {
        ExtractedDocument doc = ArchiveExtractor.ExtractSevenZipBytesInWorker(archiveBytes, cancellationToken);
        return ValueTask.FromResult(doc);
    }
}
