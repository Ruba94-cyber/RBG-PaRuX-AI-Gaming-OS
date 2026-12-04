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
        bool cleaned = false;
        try
        {
            using var work = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            work.CancelAfter(_workTimeout);
            try
            {
                (output, cleanExit) = await ReadAndConfirmExitAsync(lease, work.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTransportFailure(ex))
            {
                // Transport failures are not worker data. Never forward raw details or use another decoder.
            }
            finally
            {
                using var cleanup = new CancellationTokenSource(_cleanupTimeout);
                try
                {
                    if (lease.Identity == expectedIdentity)
                    {
                        await ObserveAsync(lease.StopAndDisposeAsync(stop: !cleanExit, cleanup.Token), cleanup.Token)
                            .ConfigureAwait(false);
                        cleanup.Token.ThrowIfCancellationRequested();
                        cleaned = true;
                    }
                }
                catch (Exception ex) when (IsTransportFailure(ex))
                {
                    // A cleanup timeout/failure is not confirmation of containment or exit.
                }
            }

            // Do not publish canceled, expired, failed, or stale output. Cleanup is independent
            // of caller cancellation so it still runs if the owner navigates away.
            if (!cleaned || !cleanExit || work.IsCancellationRequested || lease.Identity != expectedIdentity
                || output is null || output.Status == ArchiveWorkerStatus.Failed)
                return Discarded;

            var records = output.Records.ToImmutableArray();
            return work.IsCancellationRequested ? Discarded
                : new ArchiveWorkerAdmissionResult(ArchiveWorkerAdmissionStatus.Published, output.Status, records);
        }
        finally
        {
            // If cleanup could not be confirmed, fail this admission instance closed. A trusted
            // supervisor must recover/replace it after confirming the old lease is stopped.
            if (cleaned) Volatile.Write(ref _busy, 0);
        }
    }

    // Transport-only adapter: the managed supervisor owns the absolute deadline, request side
    // and exact-lease cleanup. The standalone entrance above retains its own lease/gate contract.
    internal static async Task<(ArchiveWorkerOutput? Output, bool CleanExit)> ReadAndConfirmExitAsync(
        IArchiveWorkerLease lease, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Stream pipe = lease.Output;
        if (!pipe.CanRead || pipe.CanWrite) return (null, false);
        ArchiveWorkerOutput output = await ObserveAsync(ArchiveWorkerProtocol.ReadAsync(pipe, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        // Consume output first; EOF alone is never proof of process exit.
        cancellationToken.ThrowIfCancellationRequested();
        int exitCode = await ObserveAsync(lease.WaitForExitAsync(cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return (output, exitCode == 0);
    }

    private static bool IsTransportFailure(Exception ex) =>
        ex is IOException or InvalidDataException or InvalidOperationException or OperationCanceledException or TimeoutException
            or UnauthorizedAccessException or System.ComponentModel.Win32Exception;

    private static async Task<T> ObserveAsync<T>(Task<T> task, CancellationToken cancellationToken)
    {
        try { return await task.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ObserveLateFault(task);
            throw;
        }
    }

    private static async Task ObserveAsync(Task task, CancellationToken cancellationToken)
    {
        try { await task.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ObserveLateFault(task);
            throw;
        }
    }

    private static void ObserveLateFault(Task task) =>
        _ = task.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
