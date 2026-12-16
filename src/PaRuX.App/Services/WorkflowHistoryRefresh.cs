using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>On the owning UI thread, only the newest visible history request can publish view state.</summary>
internal sealed class WorkflowHistoryRefresh(TimeSpan? timeout = null)
{
    private CancellationTokenSource? _current;

    internal void Retire()
    {
        CancellationTokenSource? retired = _current;
        _current = null;
        Cancel(retired);
    }

    internal async Task RunAsync(Func<CancellationToken, Task<List<WorkflowDto>>> list,
        Action<List<WorkflowDto>> publish, Action<Exception> fail, Action finish)
    {
        using var lifetime = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(30));
        CancellationToken token = lifetime.Token;
        CancellationTokenSource? retired = _current;
        _current = lifetime;
        Cancel(retired);
        bool OwnsRequest() => ReferenceEquals(_current, lifetime);

        try
        {
            if (!OwnsRequest()) return;
            token.ThrowIfCancellationRequested();
            var rows = await list(token).WaitAsync(token);
            if (!OwnsRequest()) return;
            token.ThrowIfCancellationRequested();
            publish(rows);
        }
        catch (Exception ex)
        {
            if (OwnsRequest())
                fail(ex is OperationCanceledException && token.IsCancellationRequested
                    ? new TimeoutException("The workflow history request timed out.", ex) : ex);
        }
        finally
        {
            if (OwnsRequest())
            {
                _current = null;
                finish();
            }
        }
    }

    private static void Cancel(CancellationTokenSource? request)
    {
        try { request?.Cancel(); }
        catch (AggregateException) { } // Model the request as retired even if a transport callback fails.
    }
}
