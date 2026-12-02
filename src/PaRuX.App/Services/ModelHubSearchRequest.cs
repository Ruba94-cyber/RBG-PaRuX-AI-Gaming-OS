using System;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services;

/// <summary>
/// Owns only the Model Hub's explicit repository search. Superseding a request cancels it,
/// but the running provider retains ownership of its token source until it finishes.
/// </summary>
internal sealed class ModelHubSearchRequest
{
    private readonly object _gate = new();
    private Operation? _active;

    public void Invalidate()
    {
        lock (_gate)
        {
            Operation? previous = _active;
            _active = null;
            previous?.Cancel();
        }
    }

    /// <summary>Called from the UI context; callbacks run there and must not await.</summary>
    public async Task RunAsync<T>(Func<CancellationToken, Task<T>> provider, Action<T> success,
        Action<Exception> failure, Action completed, Func<bool> ownsView)
    {
        var request = new Operation();
        lock (_gate)
        {
            Operation? previous = _active;
            _active = request;
            previous?.Cancel();
        }

        try
        {
            T result = await provider(request.Source.Token);
            PublishIfCurrent(() => success(result));
        }
        catch (OperationCanceledException) when (request.Source.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            PublishIfCurrent(() => failure(ex));
        }
        finally
        {
            try
            {
                PublishIfCurrent(completed);
            }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_active, request)) _active = null;
                }
                await request.DisposeAsync();
            }
        }

        void PublishIfCurrent(Action publish)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_active, request) && ownsView())
                    publish();
            }
        }
    }

    private sealed class Operation
    {
        public CancellationTokenSource Source { get; } = new();
        private Task? _cancellation;

        // Only called under the owner's lock after detaching this operation. CancelAsync marks
        // the token immediately without running provider callbacks reentrantly under the lock.
        public void Cancel() => _cancellation = Source.CancelAsync();

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_cancellation is { } cancellation)
                    await cancellation.ConfigureAwait(false);
            }
            catch (AggregateException)
            {
                // A stale provider's cancellation callback cannot fail the replacement search.
            }
            finally
            {
                Source.Dispose();
            }
        }
    }
}
