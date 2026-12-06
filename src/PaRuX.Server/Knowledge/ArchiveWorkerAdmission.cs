using System.Collections.Immutable;

namespace PaRuX.Server.Knowledge;

/// <summary>
/// Future trusted launcher adapter only. Lease identity is generated and retained by the launcher
/// outside the worker/pipe. Methods must return promptly and honor their cancellation tokens.
/// Stop/dispose must target only this lease's process and handles, never a PID looked up again.
/// </summary>
internal interface IArchiveWorkerLease
{
    Guid Identity { get; }
    Stream Output { get; }
    Task<int> WaitForExitAsync(CancellationToken cancellationToken);
    Task StopAndDisposeAsync(bool stop, CancellationToken cancellationToken);
}

internal enum ArchiveWorkerAdmissionStatus { Rejected, Discarded, Published }

internal sealed record ArchiveWorkerAdmissionResult(
    ArchiveWorkerAdmissionStatus Status,
    ArchiveWorkerStatus? WorkerStatus,
    ImmutableArray<ArchiveWorkerText> Records);

/// <summary>
/// Consumes an already-contained output lease. Never launches, retries or decodes an archive.
/// Rejected requests do not transfer lease ownership. Once admitted, this instance owns cleanup.
/// A future launcher must provide kill-on-close and enforce OS containment independently.
/// </summary>
internal sealed class ArchiveWorkerAdmission
{
    private static readonly ArchiveWorkerAdmissionResult Rejected = new(ArchiveWorkerAdmissionStatus.Rejected, null, []);
    private static readonly ArchiveWorkerAdmissionResult Discarded = new(ArchiveWorkerAdmissionStatus.Discarded, null, []);
    private readonly TimeSpan _workTimeout;
    private readonly TimeSpan _cleanupTimeout;
    private int _busy;

    internal ArchiveWorkerAdmission() : this(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(2)) { }

    internal ArchiveWorkerAdmission(TimeSpan workTimeout, TimeSpan cleanupTimeout)
    {
        if (workTimeout <= TimeSpan.Zero || workTimeout > TimeSpan.FromMinutes(2))
            throw new ArgumentOutOfRangeException(nameof(workTimeout));
        if (cleanupTimeout <= TimeSpan.Zero || cleanupTimeout > TimeSpan.FromSeconds(5))
            throw new ArgumentOutOfRangeException(nameof(cleanupTimeout));

        _workTimeout = workTimeout;
        _cleanupTimeout = cleanupTimeout;
    }

    internal async Task<ArchiveWorkerAdmissionResult> AdmitAsync(Guid expectedIdentity, IArchiveWorkerLease lease,
        CancellationToken cancellationToken)
    {
        if (expectedIdentity == Guid.Empty || lease.Identity != expectedIdentity
            || Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return Rejected;

        ArchiveWorkerOutput? output = null;
        bool cleanExit = false;
        bool safeToRelease = false;
        var work = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<(ArchiveWorkerOutput? Output, bool CleanExit)>? transport = null;
        try
        {
            work.CancelAfter(_workTimeout);
            using var cleanup = new CancellationTokenSource();
            try
            {
                transport = ReadAndConfirmExitAsync(lease, work.Token);
                (output, cleanExit) = await transport.WaitAsync(work.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTransportFailure(ex))
            {
                // Transport failures are not worker data. Never forward raw details or use another decoder.
            }
            finally
            {
                // Start cleanup promptly. Both proofs must fit within the same reserve.
                cleanup.CancelAfter(_cleanupTimeout);
                if (await ConfirmCleanupAsync(lease, expectedIdentity, stop: !cleanExit, cleanup.Token)
                        .ConfigureAwait(false) && transport is not null)
                {
                    try { await transport.WaitAsync(cleanup.Token).ConfigureAwait(false); }
                    catch (Exception) { /* Terminal failure is settled; a live task is not. */ }
                    safeToRelease = transport.IsCompleted && lease.Identity == expectedIdentity
                        && !cleanup.IsCancellationRequested;
                }
            }

            // Do not publish canceled, expired, failed, or stale output. Cleanup is independent
            // of caller cancellation so it still runs if the owner navigates away.
            if (!safeToRelease || !cleanExit || work.IsCancellationRequested || lease.Identity != expectedIdentity
                || output is null || output.Status == ArchiveWorkerStatus.Failed)
                return Discarded;

            var records = output.Records.ToImmutableArray();
            return work.IsCancellationRequested ? Discarded
                : new ArchiveWorkerAdmissionResult(ArchiveWorkerAdmissionStatus.Published, output.Status, records);
        }
        finally
        {
            // A retired transport can still hold the token after the bounded wait returns.
            // Observe its eventual failure and keep its source alive until that operation settles.
            if (transport is { IsCompleted: false })
                _ = transport.ContinueWith(static (settled, source) =>
                {
                    _ = settled.Exception;
                    ((CancellationTokenSource)source!).Dispose();
                }, work, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            else
            {
                _ = transport?.Exception;
                work.Dispose();
            }

            // Do not reopen from a late completion after quarantine.
            if (safeToRelease) Volatile.Write(ref _busy, 0);
        }
    }

    // Transport-only adapter: the managed supervisor owns the absolute deadline, request side
    // and exact-lease cleanup. Do not mask incomplete I/O with an inner WaitAsync:
    // owners bound their waits separately and can track when the transport actually ends.
    internal static async Task<(ArchiveWorkerOutput? Output, bool CleanExit)> ReadAndConfirmExitAsync(
        IArchiveWorkerLease lease, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Stream pipe = lease.Output;
        if (!pipe.CanRead || pipe.CanWrite) return (null, false);
        ArchiveWorkerOutput output = await ArchiveWorkerProtocol.ReadAsync(pipe, cancellationToken).ConfigureAwait(false);
        // Consume output first; EOF alone is never proof of process exit.
        cancellationToken.ThrowIfCancellationRequested();
        int exitCode = await lease.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return (output, exitCode == 0);
    }

    private static bool IsTransportFailure(Exception ex) =>
        ex is IOException or InvalidDataException or InvalidOperationException or OperationCanceledException or TimeoutException
            or UnauthorizedAccessException or System.ComponentModel.Win32Exception;

    // Both admission paths require the same exact lease before the cleanup
    // request and again after it completes. Without that proof no gate reopens.
    internal static async Task<bool> ConfirmCleanupAsync(IArchiveWorkerLease lease, Guid identity, bool stop,
        CancellationToken deadline)
    {
        Task? cleanup = null;
        try
        {
            if (deadline.IsCancellationRequested || lease.Identity != identity) return false;
            cleanup = lease.StopAndDisposeAsync(stop, deadline);
            await cleanup.WaitAsync(deadline).ConfigureAwait(false);
            return !deadline.IsCancellationRequested && lease.Identity == identity;
        }
        catch (Exception)
        {
            if (cleanup is not null) ObserveLateFault(cleanup);
            return false;
        }
    }

    private static void ObserveLateFault(Task task) =>
        _ = task.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
