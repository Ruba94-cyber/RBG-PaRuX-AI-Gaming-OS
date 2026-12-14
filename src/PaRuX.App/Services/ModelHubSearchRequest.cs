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

/// <summary>UI-owned identity of the explicit media query and its displayed result set.</summary>
internal sealed class MediaSearchSelection
{
    internal sealed record Lease(string Query, string Lane);

    internal string Draft { get; private set; } = string.Empty;
    internal Lease? Current { get; private set; }

    internal bool EditDraft(string text)
    {
        if (string.Equals(Draft, text, StringComparison.Ordinal)) return false;
        Draft = text;
        Retire();
        return true;
    }

    internal Lease Begin(string query, string lane) => Current = new Lease(query, lane);

    internal bool IsCurrent(Lease lease, string lane) => ReferenceEquals(Current, lease)
        && string.Equals(lease.Lane, lane, StringComparison.OrdinalIgnoreCase);

    internal void Retire() => Current = null;
}

/// <summary>One explicit query and its visible online results, owned only by the Discover panel.</summary>
internal sealed class DiscoverOnlineSearchSelection<T>
{
    internal sealed record Lease(string Query);
    private Lease? _query;
    private System.Collections.Generic.IReadOnlyList<T> _results = Array.Empty<T>();

    internal Lease? Current => _query;

    internal Lease Begin(string query)
    {
        Retire();
        return _query = new Lease(query);
    }

    internal bool Owns(Lease lease, string draft) => ReferenceEquals(_query, lease)
        && string.Equals(lease.Query, draft.Trim(), StringComparison.Ordinal);

    internal bool Publish(Lease lease, string draft, System.Collections.Generic.IReadOnlyList<T> results)
    {
        if (!Owns(lease, draft)) return false;
        _results = results;
        return true;
    }

    internal System.Collections.Generic.IReadOnlyList<T> VisibleResults(string draft) =>
        _query is { } lease && Owns(lease, draft) ? _results : Array.Empty<T>();

    internal void Retire()
    {
        _query = null;
        _results = Array.Empty<T>();
    }
}
