using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Coalesces a short-lived package-only observation. This never attests voice
/// weights or availability and is never reused across a Gaming or install transition.</summary>
internal sealed class SpeechPackageStatusProbe(TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(3);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _reader = new(1, 1);
    private Snapshot? _snapshot;
    private int _installations;
    private long _installerEpoch;

    private sealed record Snapshot(long Admission, long InstallEpoch, long Timestamp, bool Stt, bool Tts)
    {
        internal SpeechEngineStatus Project() => new() { SttInstalled = Stt, TtsInstalled = Tts };
    }

    internal void BeginInstall()
    {
        Interlocked.Increment(ref _installations);
        Interlocked.Increment(ref _installerEpoch);
        Volatile.Write(ref _snapshot, null);
    }

    internal void EndInstall()
    {
        Interlocked.Increment(ref _installerEpoch);
        Volatile.Write(ref _snapshot, null);
        Interlocked.Decrement(ref _installations);
    }

    internal async Task<SpeechEngineStatus> ReadAsync(SpeechProcessAdmission admission, Func<bool> installed,
        Func<long, CancellationToken, Task<(int ExitCode, string Stdout)>> probe, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (admission.IsClosed || Volatile.Read(ref _installations) != 0)
                return new SpeechEngineStatus();
            if (!ObserveInstalled(installed)) return new SpeechEngineStatus();
            long generation = admission.Capture();
            long installerEpoch = Volatile.Read(ref _installerEpoch);
            SpeechEngineStatus? cached = ReadCurrent(admission, generation, installerEpoch);
            if (cached is not null) return cached;

            await _reader.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!StillCurrent(admission, generation, installerEpoch) || !ObserveInstalled(installed)) return new SpeechEngineStatus();
                cached = ReadCurrent(admission, generation, installerEpoch);
                if (cached is not null) return cached;

                (int exitCode, string stdout) = await probe(generation, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (exitCode != 0 || stdout.Length > 64 || !StillCurrent(admission, generation, installerEpoch) || !ObserveInstalled(installed))
                    return new SpeechEngineStatus();
                string[] lines = stdout.Trim().Split('\n', StringSplitOptions.TrimEntries);
                if (lines is not [("True" or "False"), ("True" or "False")])
                    return new SpeechEngineStatus();
                var result = new Snapshot(generation, installerEpoch, _time.GetTimestamp(), lines[0] == "True", lines[1] == "True");
                Volatile.Write(ref _snapshot, result);
                return StillCurrent(admission, generation, installerEpoch) ? result.Project() : new SpeechEngineStatus();
            }
            finally { _reader.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return new SpeechEngineStatus(); }
    }

    private bool ObserveInstalled(Func<bool> installed)
    {
        if (installed()) return true;
        // An observed disappearance retires both the cache and any probe
        // admitted before the environment became unavailable.
        Interlocked.Increment(ref _installerEpoch);
        Volatile.Write(ref _snapshot, null);
        return false;
    }

    private SpeechEngineStatus? ReadCurrent(SpeechProcessAdmission admission, long generation, long installerEpoch)
    {
        if (Volatile.Read(ref _snapshot) is not { } entry || entry.Admission != generation
            || entry.InstallEpoch != installerEpoch || !StillCurrent(admission, generation, installerEpoch))
            return null;
        TimeSpan elapsed = _time.GetElapsedTime(entry.Timestamp);
        return elapsed >= TimeSpan.Zero && elapsed < Lifetime ? entry.Project() : null;
    }

    private bool StillCurrent(SpeechProcessAdmission admission, long generation, long installerEpoch)
    {
        if (Volatile.Read(ref _installations) != 0 || Volatile.Read(ref _installerEpoch) != installerEpoch)
            return false;
        // Check the generation and hard-off together inside the existing admission gate.
        admission.Check(generation);
        return Volatile.Read(ref _installations) == 0 && Volatile.Read(ref _installerEpoch) == installerEpoch;
    }
}
