namespace PaRuX.Server.Knowledge;

/// <summary>
/// One request on dedicated worker transport streams; no decoder or launcher is registered here.
/// The future caller must supply an already-contained projection and own both streams, closing the
/// reply after return and exiting nonzero on failure. These contracts do not establish confinement.
/// </summary>
internal static class ArchiveWorkerSession
{
    internal static async Task RunAsync(Stream request, Stream reply,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<ExtractedDocument>> project,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(reply);
        ArgumentNullException.ThrowIfNull(project);
        if (ReferenceEquals(request, reply) || !request.CanRead || !reply.CanWrite)
            throw new ArgumentException("Archive worker requires distinct readable and writable streams.");

        // No work or reply is started before exact framing, digest, and input EOF are proven.
        ReadOnlyMemory<byte> body = await ArchiveWorkerRequest.ReadAsync(request, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        ExtractedDocument document = await project(body, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        // No fallback reply or retry if transport or projection fails.
        await ArchiveWorkerRecordProjection.WriteAsync(reply, document, cancellationToken)
            .ConfigureAwait(false);
        await reply.FlushAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }
}
