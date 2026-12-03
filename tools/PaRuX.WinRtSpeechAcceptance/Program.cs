using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using PaRuX.Services;

namespace PaRuX.WinRtSpeechAcceptance;

internal static class Program
{
    private const string Consent = "--allow-audible-fixture";
    private const int FixturePeak = 64; // 0.20% of full-scale PCM16, about -54 dBFS peak.
    private static readonly string? Build = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
    private static string? EmbeddedSource => Build?.Split('+', 2).ElementAtOrDefault(1);

    [MTAThread]
    private static int Main(string[] args)
    {
        // These guards precede any call that can construct a Windows MediaPlayer.
        if (!OperatingSystem.IsWindows())
            return Report("BLOCKED", "requires Windows", []);
        if (args.Length != 3 || args[0] != Consent || args[1] != "--expected-source")
            return Report("BLOCKED", "explicit audible fixture consent required", []);
        if (args[2].Length is not (40 or 64) || !args[2].All(c => c is >= 'a' and <= 'f' or >= '0' and <= '9') ||
            !string.Equals(args[2], EmbeddedSource, StringComparison.Ordinal))
            return Report("BLOCKED", "expected source does not match the built assembly", []);
        if (!Environment.UserInteractive || !IsInteractiveSession())
            return Report("BLOCKED", "requires an interactive Windows user session", []);
        return RunAsync().GetAwaiter().GetResult();
    }

    private static bool IsInteractiveSession()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return process.SessionId > 0;
        }
        catch (Exception) { return false; }
    }

    private static async Task<int> RunAsync()
    {
        var lanes = new List<Lane>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        void Cancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            deadline.Cancel();
        }
        Console.CancelKeyPress += Cancel;
        try
        {
            var playback = new SpeechStreamingPlaybackSession(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(2));
            var normal = await DrainAsync(playback, deadline.Token).ConfigureAwait(false);
            lanes.Add(DrainLane("normal-drain", normal));
            if (normal != SpeechPlaybackOutcome.Completed)
                return Report("FAIL", "initial native drain not confirmed", lanes);

            var stop = await StopStalledProducerAsync(playback, deadline.Token).ConfigureAwait(false);
            lanes.Add(stop);
            if (stop.Status != "PASS")
                return Report("FAIL", "stalled native turn did not confirm Stop", lanes);

            var fresh = await DrainAsync(playback, deadline.Token).ConfigureAwait(false);
            lanes.Add(DrainLane("fresh-turn-drain", fresh));
            return Report(fresh == SpeechPlaybackOutcome.Completed ? "PASS" : "FAIL",
                fresh == SpeechPlaybackOutcome.Completed ? null : "fresh native turn did not drain", lanes);
        }
        catch (OperationCanceledException)
        {
            return Report("FAIL", "operator canceled or acceptance deadline reached", lanes);
        }
        catch (Exception)
        {
            return Report("FAIL", "Windows playback probe did not complete", lanes);
        }
        finally { Console.CancelKeyPress -= Cancel; }
    }

    private static Lane DrainLane(string name, SpeechPlaybackOutcome outcome) =>
        outcome == SpeechPlaybackOutcome.Completed
            ? new(name, "PASS", outcome.ToString(), SinkSettled: true, MediaEndedAfterQueueEof: true)
            : new(name, "FAIL", outcome.ToString());

    private static Task<SpeechPlaybackOutcome> DrainAsync(SpeechStreamingPlaybackSession playback, CancellationToken ct) =>
        playback.RunAsync(async (queue, token) =>
        {
            int samples = SpeechPcmPlaybackQueue.SampleRate / 8; // Two 125 ms pieces; no file or recording.
            byte[] first = MakeFixture(0, samples);
            byte[] second = MakeFixture(samples, samples);
            await WriteAsync(queue, first, token).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromMilliseconds(60), token).ConfigureAwait(false);
            await WriteAsync(queue, second, token).ConfigureAwait(false);
            queue.Complete();
        }, WinRtSpeechPlaybackSink.PlayAsync, ct);

    private static async Task<Lane> StopStalledProducerAsync(SpeechStreamingPlaybackSession playback, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reachedStall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int producerCanceled = 0;
        int sinkSettled = 0;
        Task<SpeechPlaybackOutcome> turn = playback.RunAsync(async (queue, token) =>
        {
            try
            {
                // More independently queued segments than the FIFO slot count. Reaching
                // the stall proves the native sample callback has pulled at least one slot.
                int samples = SpeechPcmPlaybackQueue.SampleRate / 200;
                for (int slot = 0; slot <= SpeechPcmPlaybackQueue.CapacityBlocks; slot++)
                    await WriteAsync(queue, MakeFixture(slot * samples, samples), token).ConfigureAwait(false);
                reachedStall.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Volatile.Write(ref producerCanceled, 1);
                throw;
            }
        }, async (source, token) =>
        {
            try { return await WinRtSpeechPlaybackSink.PlayAsync(source, token).ConfigureAwait(false); }
            finally { Volatile.Write(ref sinkSettled, 1); }
        }, stop.Token);

        try
        {
            Task first = await Task.WhenAny(reachedStall.Task, turn).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            if (!ReferenceEquals(first, reachedStall.Task) || turn.IsCompleted)
                return new("stop-during-stall", "FAIL", (await turn.ConfigureAwait(false)).ToString(), NativePullObserved: false);

            stop.Cancel();
            SpeechPlaybackOutcome outcome = await turn.WaitAsync(TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
            bool producerStopped = Volatile.Read(ref producerCanceled) != 0;
            bool nativeSinkSettled = Volatile.Read(ref sinkSettled) != 0;
            return new("stop-during-stall",
                outcome == SpeechPlaybackOutcome.Stopped && producerStopped && nativeSinkSettled ? "PASS" : "FAIL",
                outcome.ToString(), NativePullObserved: true, ProducerCanceled: producerStopped, SinkSettled: nativeSinkSettled);
        }
        catch (TimeoutException)
        {
            stop.Cancel();
            await turn.ConfigureAwait(false);
            return new("stop-during-stall", "FAIL", "native pull or stop confirmation exceeded deadline");
        }
        finally { stop.Cancel(); }
    }

    private static byte[] MakeFixture(int startSample, int sampleCount)
    {
        var pcm = new byte[sampleCount * SpeechPcmPlaybackQueue.SampleBytes];
        for (int i = 0; i < sampleCount; i++)
        {
            double angle = 2 * Math.PI * 440 * (startSample + i) / SpeechPcmPlaybackQueue.SampleRate;
            short sample = (short)Math.Round(FixturePeak * Math.Sin(angle));
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), sample);
        }
        return pcm;
    }

    private static ValueTask WriteAsync(SpeechPcmPlaybackQueue queue, byte[] pcm, CancellationToken token) =>
        queue.WriteAsync(pcm, pcm.Length / SpeechPcmPlaybackQueue.SampleBytes, SpeechPcmPlaybackQueue.SampleRate,
            SpeechPcmPlaybackQueue.Channels, SpeechPcmPlaybackQueue.Format, token);

    private static int Report(string status, string? reason, IReadOnlyList<Lane> lanes)
    {
        var present = lanes.ToDictionary(lane => lane.Name, StringComparer.Ordinal);
        var ordered = new[] { "normal-drain", "stop-during-stall", "fresh-turn-drain" }
            .Select(name => present.TryGetValue(name, out var lane) ? lane : new Lane(name, "NOT RUN", null)).ToArray();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            scope = "WinRT PCM fixture lifecycle only",
            build = Build,
            embeddedSource = EmbeddedSource,
            status,
            reason,
            measuredAudibleLatency = false,
            pcm = new { sampleRate = SpeechPcmPlaybackQueue.SampleRate, channels = SpeechPcmPlaybackQueue.Channels, peakPcm16 = FixturePeak },
            checks = ordered
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        return status == "PASS" ? 0 : status == "BLOCKED" ? 2 : 1;
    }

    private sealed record Lane(string Name, string Status, string? Outcome, bool? NativePullObserved = null,
        bool? ProducerCanceled = null, bool? SinkSettled = null, bool? MediaEndedAfterQueueEof = null);
}
