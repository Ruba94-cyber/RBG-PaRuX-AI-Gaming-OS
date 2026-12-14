using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services;

internal enum SpeechPcmReadState { Data, AwaitingData, Drained, Aborted }

internal enum SpeechPcmProviderFailure { None, Failed, TimedOut, LocalAssetsUnavailable }

internal readonly record struct SpeechPcmReadResult(SpeechPcmReadState State, int BytesRead);

/// <summary>
/// One speech turn's bounded PCM16 FIFO, for one logical producer and one logical consumer.
/// The consumer pulls into a caller-owned quantum buffer without awaiting a network frame.
/// Drained means the FIFO is empty after normal completion; it does not mean the device played it.
/// A native owner must separately stop/reset its own queued device buffers on abort.
/// </summary>
internal sealed class SpeechPcmPlaybackQueue
{
    internal const int SampleRate = 24_000;
    internal const int Channels = 1;
    internal const string Format = "pcm_s16le";
    internal const int SampleBytes = sizeof(short);
    internal const int BlockBytes = 4_800; // 100 ms of the fixed mono PCM16 format.
    internal const int CapacityBlocks = 8;
    internal const int CapacityBytes = BlockBytes * CapacityBlocks;
    internal const int MaxFrameBytes = 512 * 1024;

    private readonly object _gate = new();
    private readonly byte[] _samples = new byte[CapacityBytes];
    private readonly int[] _lengths = new int[CapacityBlocks];
    private TaskCompletionSource? _spaceAvailable;
    private int _head, _headOffset, _count;
    private bool _writing, _completed, _aborted;
    private SpeechPcmProviderFailure _providerFailure;

    internal SpeechPcmProviderFailure ProviderFailure
    {
        get { lock (_gate) return _providerFailure; }
    }

    /// <summary>
    /// Accept already decoded bytes, matching the payload and metadata of one validated audio frame.
    /// The caller retains the source and must not mutate it before the write completes. An interrupted
    /// write aborts the whole turn because some samples may already have reached the consumer.
    /// </summary>
    internal async ValueTask WriteAsync(ReadOnlyMemory<byte> pcm, int sampleCount, int sampleRate,
        int channels, string format, CancellationToken cancellationToken)
    {
        if (sampleRate != SampleRate || channels != Channels || !string.Equals(format, Format, StringComparison.Ordinal)
            || sampleCount <= 0 || pcm.Length is 0 or > MaxFrameBytes
            || pcm.Length % SampleBytes != 0 || pcm.Length / SampleBytes != sampleCount)
            throw new InvalidDataException("Invalid PCM speech playback frame.");

        lock (_gate)
        {
            EnsureWritable();
            if (_writing) throw new InvalidOperationException("The PCM playback queue already has a writer.");
            _writing = true;
        }

        try
        {
            int offset = 0;
            while (offset < pcm.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Task? wait = null;
                lock (_gate)
                {
                    EnsureWritable();
                    if (_count == CapacityBlocks)
                    {
                        _spaceAvailable ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        wait = _spaceAvailable.Task;
                    }
                    else
                    {
                        int bytes = Math.Min(BlockBytes, pcm.Length - offset);
                        int tail = (_head + _count) % CapacityBlocks;
                        pcm.Span.Slice(offset, bytes).CopyTo(_samples.AsSpan(tail * BlockBytes, bytes));
                        _lengths[tail] = bytes;
                        ++_count;
                        offset += bytes;
                    }
                }
                if (wait is not null) await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Abort();
            throw;
        }
        finally
        {
            lock (_gate) _writing = false;
        }
    }

    /// <summary>Single-consumer pull: the returned byte count is aligned; the remaining destination is untouched.</summary>
    internal SpeechPcmReadResult ReadAvailable(Span<byte> destination)
    {
        if (destination.Length is < SampleBytes or > CapacityBytes || destination.Length % SampleBytes != 0)
            throw new ArgumentOutOfRangeException(nameof(destination));

        lock (_gate)
        {
            if (_aborted) return new(SpeechPcmReadState.Aborted, 0);
            if (_count == 0) return new(_completed ? SpeechPcmReadState.Drained : SpeechPcmReadState.AwaitingData, 0);

            int copied = 0;
            while (_count > 0 && copied < destination.Length)
            {
                int bytes = Math.Min(destination.Length - copied, _lengths[_head] - _headOffset);
                _samples.AsSpan(_head * BlockBytes + _headOffset, bytes).CopyTo(destination[copied..]);
                _headOffset += bytes;
                copied += bytes;
                if (_headOffset != _lengths[_head]) continue;
                _head = (_head + 1) % CapacityBlocks;
                _headOffset = 0;
                --_count;
                SignalSpaceAvailable();
            }
            return new(SpeechPcmReadState.Data, copied);
        }
    }

    /// <summary>Call only once the network turn has received a validated, successful terminal frame.</summary>
    internal void Complete()
    {
        lock (_gate)
        {
            EnsureWritable();
            if (_writing) throw new InvalidOperationException("Finish writing PCM before completing the queue.");
            _completed = true;
        }
    }

    /// <summary>Discard unread samples and wake any producer waiting for space.</summary>
    internal void Abort(SpeechPcmProviderFailure providerFailure = SpeechPcmProviderFailure.None)
    {
        lock (_gate)
        {
            if (_aborted) return;
            // Publish the first terminal reason before readers can see Aborted.
            if (!_completed) _providerFailure = providerFailure;
            _aborted = true;
            _count = 0;
            _headOffset = 0;
            SignalSpaceAvailable();
        }
    }

    private void EnsureWritable()
    {
        if (_aborted || _completed) throw new InvalidOperationException("The PCM playback queue is closed.");
    }

    private void SignalSpaceAvailable()
    {
        _spaceAvailable?.TrySetResult();
        _spaceAvailable = null;
    }
}
