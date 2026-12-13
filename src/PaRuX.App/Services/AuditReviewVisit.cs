using System;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services;

/// <summary>UI-thread ownership of one explicit local audit read and all paging/copy using it.</summary>
internal sealed class AuditReviewVisit
{
    internal sealed class Read
    {
        private readonly CancellationTokenSource _source = new();
        internal Read(object visualRoot)
        {
            VisualRoot = visualRoot;
            Token = _source.Token;
        }
        internal object VisualRoot { get; }
        internal CancellationToken Token { get; }

        internal void Retire()
        {
            // Cancellation callbacks are not entitled to keep the view alive or abort
            // shadow retirement. Any in-flight completion still must own this read.
            try { _source.Cancel(); }
            catch (AggregateException) { }
            finally { _source.Dispose(); }
        }
    }

    internal Read? Current { get; private set; }

    internal Read? Begin(object? visibleRoot)
    {
        if (visibleRoot is null) return null;
        Retire();
        return Current = new Read(visibleRoot);
    }

    internal bool Owns(Read? read, object? visibleRoot) =>
        read is not null && ReferenceEquals(Current, read) &&
        ReferenceEquals(read.VisualRoot, visibleRoot) && !read.Token.IsCancellationRequested;

    internal void Retire()
    {
        Read? prior = Current;
        Current = null;
        prior?.Retire();
    }

    internal async Task<T?> ReadIfCurrentAsync<T>(Read read, Func<object?> visibleRoot,
        Func<CancellationToken, Task<T>> fetch) where T : class
    {
        if (!Owns(read, visibleRoot())) return null;
        T result = await fetch(read.Token);
        return Owns(read, visibleRoot()) ? result : null;
    }
}
