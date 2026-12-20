using System;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services;

/// <summary>Bounds display of an already authorized snapshot. It never renews the session.</summary>
internal static class NamedHistoryPresentation
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan ResponseLimit = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan MaximumDisplay = TimeSpan.FromSeconds(30);

    internal static async Task ObserveAsync(Func<bool> current, Func<CancellationToken, Task<bool>> check,
        Action close, CancellationToken dismissed, TimeProvider? clock = null,
        Func<TimeSpan, CancellationToken, Task>? wait = null)
    {
        clock ??= TimeProvider.System;
        wait ??= (duration, ct) => Task.Delay(duration, clock, ct);
        long opened = clock.GetTimestamp();
        try
        {
            while (!dismissed.IsCancellationRequested && current())
            {
                TimeSpan remaining = Remaining();
                if (remaining <= TimeSpan.Zero) break;
                await wait(Shorter(Interval, remaining), dismissed);
                if (dismissed.IsCancellationRequested || !current()) break;
                remaining = Remaining();
                if (remaining <= TimeSpan.Zero) break;
                using var deadline = new CancellationTokenSource(Shorter(ResponseLimit, remaining), clock);
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(dismissed, deadline.Token);
                Task<bool> reply = ConfirmAsync(probe.Token);
                // Even if a transport is late to honor cancellation, it cannot extend display.
                if (!await reply.WaitAsync(probe.Token) || probe.IsCancellationRequested || !current())
                    break;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // An unconfirmed check has the same presentation outcome as unavailable.
        }
        if (!dismissed.IsCancellationRequested) close();

        async Task<bool> ConfirmAsync(CancellationToken ct)
        {
            try { return await check(ct); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
        }

        TimeSpan Remaining() => MaximumDisplay - clock.GetElapsedTime(opened);
        static TimeSpan Shorter(TimeSpan a, TimeSpan b) => a < b ? a : b;
    }
}
