using System.Globalization;
using System.Security.Cryptography;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Fixed, bounded PCM track for an explicitly narrated export. No caller path or command text is accepted.</summary>
internal sealed class StoryNarrationTrack
{
    internal const int Rate = 48_000;
    internal const int BytesPerFrame = 4;
    internal const long MaxSceneUs = StoryCanonicalPcm.MaximumSeconds * 1_000_000L;
    private static readonly byte[] SilenceBuffer = new byte[32 * 1024];
    private readonly Audio?[] _audio;
    private sealed record Audio(byte[] Wave, StoryCanonicalPcm.Witness Pcm);

    private StoryNarrationTrack(Audio?[] audio, bool holdLastFrame)
    {
        _audio = audio;
        HoldLastFrame = holdLastFrame;
    }

    internal bool HoldLastFrame { get; }
    internal int RequiredFramesAt24Fps(int index)
    {
        if (_audio[index] is not { } audio) return 0;
        // Exact rational length of the admitted PCM; round only to the next whole visual frame.
        return checked((int)((audio.Pcm.Frames * 24L + audio.Pcm.Rate - 1) / audio.Pcm.Rate));
    }

    internal int SceneCount => _audio.Length;

    internal static StoryNarrationTrack? Admit(StoryNarratedExportRequest? request)
    {
        if (request?.Narration is not { Count: >= 1 and <= StoryClipProvenance.MaximumClips }
            || !StoryClipProvenance.ValidRequest(request.Selection))
            return null;
        var revisions = request.Selection.Clips.Select((clip, index) => (clip.RevisionId, index))
            .ToDictionary(item => item.RevisionId, item => item.index, StringComparer.OrdinalIgnoreCase);
        var selected = new Audio?[revisions.Count];
        long total = 0;
        foreach (var item in request.Narration)
        {
            if (item?.Wave is not { Length: >= StoryCanonicalPcm.MinimumBytes and <= StoryCanonicalPcm.MaximumBytes } bytes
                || item.RevisionId is null || !revisions.TryGetValue(item.RevisionId, out int index) || selected[index] != null
                || bytes.Length > StoryNarratedExportRequest.MaximumNarrationBytes - total
                || item.Sha256 is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigit)
                || !StoryCanonicalPcm.TryInspect(bytes, out var pcm)
                || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(digest)))
                return null;
            selected[index] = new(bytes, pcm);
            total += bytes.Length;
        }
        return new(selected, request.HoldLastFrameForNarration);
    }

    /// <summary>Compute per-scene time boundaries from the cumulative timeline, not independent rounding.</summary>
    internal static int SceneFrameCount(long priorUs, long durationUs)
    {
        if (priorUs < 0 || durationUs is < 100_000 or > MaxSceneUs || priorUs > StoryClipProvenance.MaximumClips * MaxSceneUs - durationUs)
            throw new InvalidDataException("A story scene exceeded the narration timing limits.");
        static long Frames(long us) => (us * Rate + 500_000) / 1_000_000;
        return (int)(Frames(priorUs + durationUs) - Frames(priorUs));
    }

    internal async Task AppendSceneAsync(int ordinal, long priorUs, long durationUs, string work, Stream track,
        Func<string, string, int, CancellationToken, Task> resample, CancellationToken ct, int? exactVideoFrames = null)
    {
        if (HoldLastFrame && exactVideoFrames is not > 0)
            throw new InvalidDataException("This narration mode requires an exact visual frame count.");
        int frames = SceneFrameCount(priorUs, durationUs);
        int targetBytes = frames * BytesPerFrame;
        ct.ThrowIfCancellationRequested();
        if (_audio[ordinal] is not { } audio)
        {
            int remaining = targetBytes;
            while (remaining > 0)
            {
                int count = Math.Min(remaining, SilenceBuffer.Length);
                await track.WriteAsync(SilenceBuffer.AsMemory(0, count), ct).ConfigureAwait(false);
                remaining -= count;
            }
            return;
        }

        // Do not truncate narration (nor shrink the video) to make an invalid pairing appear to work.
        if (HoldLastFrame && exactVideoFrames is { } visualFrames
            ? RequiredFramesAt24Fps(ordinal) > visualFrames
            : audio.Pcm.Frames * 1_000_000L > durationUs * audio.Pcm.Rate)
            throw new StoryNarrationTooLongException();

        string number = (ordinal + 1).ToString("00", CultureInfo.InvariantCulture);
        string source = "voice-" + number + ".wav";
        string output = "voice-" + number + ".pcm";
        string sourcePath = Path.Combine(work, source);
        string outputPath = Path.Combine(work, output);
        await using (var file = new FileStream(sourcePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 32 * 1024, true))
        {
            await file.WriteAsync(audio.Wave, ct).ConfigureAwait(false);
            await file.FlushAsync(ct).ConfigureAwait(false);
        }
        await resample(source, output, frames, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if ((File.GetAttributes(outputPath) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("The generated story audio is not an ordinary scratch file.");
        await using (var file = new FileStream(outputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 32 * 1024, true))
        {
            if (file.Length != targetBytes) throw new InvalidDataException("The normalized narration length is not exact.");
            byte[] staging = new byte[32 * 1024];
            for (int remaining = targetBytes; remaining > 0;)
            {
                int count = Math.Min(remaining, staging.Length);
                await file.ReadExactlyAsync(staging.AsMemory(0, count), ct).ConfigureAwait(false);
                await track.WriteAsync(staging.AsMemory(0, count), ct).ConfigureAwait(false);
                remaining -= count;
            }
            if (await file.ReadAsync(staging.AsMemory(0, 1), ct).ConfigureAwait(false) != 0)
                throw new InvalidDataException("The normalized narration changed during the read.");
        }
        File.Delete(outputPath);
        File.Delete(sourcePath);
    }
}

internal sealed class StoryNarrationTooLongException : Exception;
