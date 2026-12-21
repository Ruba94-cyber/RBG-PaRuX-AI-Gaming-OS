using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services;

/// <summary>One bounded decoder demand for the exact file already held by the review.</summary>
internal sealed class ChatVideoHeldInput(long length, CancellationToken token)
{
    internal const long MaximumBytes = 512L * 1024 * 1024;
    private const int ChunkBytes = 64 * 1024;
    private readonly TaskCompletionSource<bool> _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _state;
    private bool Admitted => length is > 0 and <= MaximumBytes && !token.IsCancellationRequested;
    internal bool IsComplete => Admitted && Volatile.Read(ref _state) == 2;

    internal async Task<bool> FeedAsync(Func<Memory<byte>, long, CancellationToken, ValueTask<int>> read,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> write, Func<CancellationToken, Task> close)
    {
        if (!Admitted || Interlocked.CompareExchange(ref _state, 1, 0) != 0)
        {
            Refuse();
            return false;
        }
        try
        {
            var buffer = new byte[ChunkBytes];
            long offset = 0;
            while (offset < length)
            {
                RequireActive();
                int wanted = (int)Math.Min(buffer.Length, length - offset);
                int seen = await read(buffer.AsMemory(0, wanted), offset, token).ConfigureAwait(false);
                RequireActive();
                if (seen <= 0 || seen > wanted) throw new InvalidDataException("The reviewed video stream ended early.");
                await write(buffer.AsMemory(0, seen), token).ConfigureAwait(false);
                offset += seen;
            }
            RequireActive();
            if (await read(buffer.AsMemory(0, 1), offset, token).ConfigureAwait(false) != 0)
                throw new InvalidDataException("The reviewed video stream exceeded its recorded length.");
            RequireActive();
            await close(token).ConfigureAwait(false);
            if (!Admitted || Interlocked.CompareExchange(ref _state, 2, 1) != 1)
            {
                Refuse();
                return false;
            }
            _completed.TrySetResult(true);
            return true;
        }
        finally
        {
            if (!IsComplete) Refuse();
        }
    }

    private void RequireActive()
    {
        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _state) != 1) throw new InvalidDataException("The reviewed video input is no longer available.");
    }

    internal void Refuse()
    {
        Interlocked.Exchange(ref _state, 3);
        _completed.TrySetResult(false);
    }

    internal async Task RequireCompleteAsync()
    {
        if (!await _completed.Task.WaitAsync(token).ConfigureAwait(false) || !IsComplete)
            throw new InvalidDataException("The decoder did not consume the exact reviewed video.");
    }
}
