using Microsoft.ML.OnnxRuntime;

namespace PaRuX.Server;

/// <summary>One already admitted MiniLM inference item; no session cancellation or early lease retirement.</summary>
internal static class MiniLmRunCancellation
{
    internal static TResult Run<TOptions, TResult>(CancellationToken ct, Func<TOptions> create,
        Action<TOptions> requestTermination, Func<TOptions, TResult> run)
        where TOptions : class, IDisposable where TResult : class, IDisposable
    {
        ct.ThrowIfCancellationRequested();
        using var options = create();
        // This options instance belongs to this item only. Registration disposal
        // drains a concurrent callback before options can be destroyed.
        using var registration = ct.UnsafeRegister(static (state, _) =>
        {
            var (exact, stop) = ((TOptions, Action<TOptions>))state!;
            try { stop(exact); }
            catch (OnnxRuntimeException) { } // The request is best-effort; wait for native to return.
        }, (options, requestTermination));

        TResult? unclaimed = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            unclaimed = run(options);
            ct.ThrowIfCancellationRequested();
            TResult result = unclaimed;
            unclaimed = null;
            return result;
        }
        catch (OnnxRuntimeException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        finally
        {
            // A runtime that returns normally after cancellation still cannot
            // publish its results, or leave an unclaimed native output alive.
            unclaimed?.Dispose();
        }
    }
}
