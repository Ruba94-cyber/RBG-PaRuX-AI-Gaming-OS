using System;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services;

/// <summary>A full Model Hub refresh owns its token until all provider tasks settle.</summary>
internal sealed class ModelHubRefreshRequest
{
    private readonly object _gate = new();
    private Lease? _active;

    public Lease Begin()
    {
        lock (_gate)
        {
            Lease? old = _active;
            var current = new Lease(this);
            _active = current;
            old?.Cancel();
            return current;
        }
    }

    public void Invalidate()
    {
        lock (_gate)
        {
            Lease? old = _active;
            _active = null;
            old?.Cancel();
        }
    }

    internal sealed class Lease(ModelHubRefreshRequest owner) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _source = new();
        private Task? _cancel;

        // Convert a provider's synchronous throw into a faulted task as well, so Task.WhenAll
        // still joins the other providers that already own this token.
        public async Task<T> Start<T>(Func<CancellationToken, Task<T>> provider) =>
            await provider(_source.Token).ConfigureAwait(false);

        /// <summary>Check before publishing state, errors or cleanup on the UI dispatcher.</summary>
        public bool IsCurrent
        {
            get
            {
                lock (owner._gate) return ReferenceEquals(owner._active, this);
            }
        }

        // Called only while detaching this lease under the owner's lock. Async cancellation
        // does not execute provider callbacks on the publishing UI dispatcher's stack.
        internal void Cancel() => _cancel = _source.CancelAsync();

        public async ValueTask DisposeAsync()
        {
            lock (owner._gate)
            {
                if (ReferenceEquals(owner._active, this)) owner._active = null;
            }

            try
            {
                if (_cancel is { } cancellation) await cancellation.ConfigureAwait(false);
            }
            catch (AggregateException)
            {
                // A stale provider's callback failure cannot fail or undo a newer refresh.
            }
            finally
            {
                _source.Dispose();
            }
        }
    }
}
