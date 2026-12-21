using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

internal static class StoryNarrationWav
{
    internal const int MaximumSeconds = StoryCanonicalPcm.MaximumSeconds;
    internal const int MaximumBytes = StoryCanonicalPcm.MaximumBytes;
    private const FileAttributes RecallAttributes = (FileAttributes)0x00440000; // RECALL_ON_OPEN or RECALL_ON_DATA_ACCESS
    private const int MinimumBytes = StoryCanonicalPcm.MinimumBytes;
    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal sealed record Audio(byte[] Bytes, int Frames, int Rate, int Channels)
    {
        internal double DurationSeconds => (double)Frames / Rate;
        internal StoryNarrationReceipt Receipt(string id) =>
            new(id, Convert.ToHexString(SHA256.HashData(Bytes)), Bytes.Length, Frames, Rate, Channels);
    }

    /// <summary>Reads strict little-endian 16-bit integer PCM; emits only canonical format+sample bytes.</summary>
    internal static Audio Parse(ReadOnlySpan<byte> wav)
    {
        if (wav.Length is < MinimumBytes or > MaximumBytes || !wav[..4].SequenceEqual("RIFF"u8)
            || !wav.Slice(8, 4).SequenceEqual("WAVE"u8) || U32(wav, 4) != wav.Length - 8)
            throw Invalid();

        int rate = 0, channels = 0, alignment = 0, data = 0, dataBytes = 0, chunks = 0;
        for (int position = 12; position < wav.Length;)
        {
            if (++chunks > 16 || wav.Length - position < 8) throw Invalid();
            ReadOnlySpan<byte> tag = wav.Slice(position, 4);
            uint size = U32(wav, position + 4);
            int start = position + 8;
            long next = (long)start + size + (size & 1);
            if (next > wav.Length || ((size & 1) != 0 && wav[(int)next - 1] != 0)) throw Invalid();

            if (tag.SequenceEqual("fmt "u8))
            {
                if (size != 16 || rate != 0 || data != 0 || U16(wav, start) != 1 || U16(wav, start + 14) != 16)
                    throw Invalid();
                channels = U16(wav, start + 2);
                uint hz = U32(wav, start + 4);
                if (channels is < 1 or > 2 || hz is not (16_000 or 24_000 or 44_100 or 48_000)) throw Invalid();
                rate = (int)hz;
                alignment = channels * 2;
                if (U16(wav, start + 12) != alignment || U32(wav, start + 8) != rate * alignment) throw Invalid();
            }
            else if (tag.SequenceEqual("data"u8))
            {
                if (data != 0 || rate == 0 || size == 0 || size % alignment != 0
                    || size / alignment > rate * MaximumSeconds) throw Invalid();
                data = start;
                dataBytes = (int)size;
            }
            else if (!(tag.SequenceEqual("JUNK"u8) || tag.SequenceEqual("PAD "u8)
                || (tag.SequenceEqual("LIST"u8) && size >= 4 && wav.Slice(start, 4).SequenceEqual("INFO"u8))))
                throw Invalid();
            position = (int)next;
        }
        if (data == 0 || rate == 0) throw Invalid();

        // Canonical output omits metadata (which may contain private titles, comments or names).
        byte[] bytes = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), (uint)bytes.Length - 8);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(22, 2), (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24, 4), (uint)rate);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), (uint)(rate * alignment));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(32, 2), (ushort)alignment);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(34, 2), 16);
        "data"u8.CopyTo(bytes.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40, 4), (uint)dataBytes);
        wav.Slice(data, dataBytes).CopyTo(bytes.AsSpan(44));
        return new Audio(bytes, dataBytes / alignment, rate, channels);
    }

    internal static async Task<Audio> ReadPickedAsync(string path, string profileRoot, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(profileRoot) || !Path.IsPathFullyQualified(path)
            || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)
            || Path.GetFileName(path).Contains(':') || !string.Equals(Path.GetExtension(path), ".wav", StringComparison.OrdinalIgnoreCase))
            throw Invalid();
        string full = Path.GetFullPath(path);
        string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profileRoot)) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(parent, PathComparison) || (OperatingSystem.IsWindows()
            && new DriveInfo(Path.GetPathRoot(full)!).DriveType != DriveType.Fixed))
            throw Invalid();
        return Parse(await ReadBoundedAsync(full, null, ct).ConfigureAwait(false));
    }

    internal static string ScopedDirectory(string managedRoot, ChatCharacterReferencePolicy.NarrationTarget target)
    {
        RequireLocalRoot(managedRoot);
        return Path.Combine(managedRoot, GuidComponent(target.ConversationId), GuidComponent(target.ScopeId),
            GuidComponent(target.SceneId), GuidComponent(target.RevisionId));
    }

    internal static async Task<(StoryNarrationReceipt Receipt, string FullPath)> SaveAsync(
        string managedRoot, Audio audio, CancellationToken ct)
    {
        RequireLocalRoot(managedRoot);
        RefuseRedirects(managedRoot, allowMissing: true, isDirectory: true);
        Directory.CreateDirectory(managedRoot);
        RefuseRedirects(managedRoot, allowMissing: false, isDirectory: true);
        ProtectManagedRoot(managedRoot);
        string id = Guid.NewGuid().ToString("N");
        string path = ManagedFile(managedRoot, id);
        string staging = Path.Combine(managedRoot, id + ".partial");
        bool created = false;
        try
        {
            await using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                created = true;
                await stream.WriteAsync(audio.Bytes.AsMemory(), ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(staging, path);
            created = false;
            return (audio.Receipt(id), path);
        }
        finally
        {
            if (created) { try { File.Delete(staging); } catch { } }
        }
    }

    /// <summary>Publish only the precise bytes from the held reviewed ordinary WAV, as a new scoped local copy.</summary>
    internal static async Task<bool> CommitReviewedWaveCopyAsync(string managedRoot, Audio audio,
        ChatWavNarrationHandoff.Wave proof, Func<bool> ownsWrite, Func<StoryNarrationReceipt, bool> commit, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !ownsWrite()) return false;
        string asset = Guid.NewGuid().ToString("N");
        var receipt = audio.Receipt(asset);
        if (!proof.Matches(receipt)) return false;
        RequireLocalRoot(managedRoot);
        RefuseRedirects(managedRoot, allowMissing: true, isDirectory: true);
        Directory.CreateDirectory(managedRoot);
        RefuseRedirects(managedRoot, allowMissing: false, isDirectory: true);
        ProtectManagedRoot(managedRoot);
        RequireOrdinaryWindowsStagePath(managedRoot, directory: true);
        ct.ThrowIfCancellationRequested();
        if (!ownsWrite()) return false;

        string staging = Path.Combine(managedRoot, asset + ".partial");
        string final = ManagedFile(managedRoot, asset);
        using var output = DocumentFileIntake.OpenWindowsStage(staging, needRead: true);
        bool retained = false;
        try
        {
            DocumentFileIntake.VerifyWindowsHandle(output.SafeFileHandle, staging);
            if (!ownsWrite()) return false;
            await output.WriteAsync(audio.Bytes.AsMemory(), ct);
            await Task.Run(() => output.Flush(flushToDisk: true), ct);
            output.Position = 0;
            if (output.Length != proof.Size || Convert.ToHexString(await SHA256.HashDataAsync(output, ct)) != proof.Sha256
                || !ownsWrite()) return false;
            ct.ThrowIfCancellationRequested();
            RequireOrdinaryWindowsStagePath(managedRoot, directory: true);
            if (!DocumentFileIntake.RenameWindowsStage(output.SafeFileHandle, final)) return false;
            DocumentFileIntake.VerifyWindowsHandle(output.SafeFileHandle, final);
            retained = ownsWrite() && !ct.IsCancellationRequested && commit(receipt);
            return retained;
        }
        finally
        {
            if (!retained) DocumentFileIntake.DiscardWindowsStage(output.SafeFileHandle);
        }
    }

    internal static bool IsReceipt(StoryNarrationReceipt? receipt) =>
        receipt != null && Guid.TryParseExact(receipt.AssetId, "N", out Guid id) && id != Guid.Empty
        && ChatCharacterReferencePolicy.IsDigest(receipt.Sha256) && receipt.SizeBytes is >= MinimumBytes and <= MaximumBytes
        && (receipt.SampleRate is 16_000 or 24_000 or 44_100 or 48_000)
        && (receipt.Channels is 1 or 2) && receipt.Frames > 0 && receipt.Frames <= receipt.SampleRate * MaximumSeconds
        && receipt.SizeBytes == 44 + (long)receipt.Frames * receipt.Channels * 2;

    internal static async Task VerifyRestoreAsync(string managedRoot, Conversation owner,
        ChatCharacterReferencePolicy.NarrationRestore selection, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ChatCharacterReferencePolicy.MatchesNarrationRestore(owner, selection)) throw Invalid();
        string source = ScopedDirectory(managedRoot, selection.Target);
        _ = await ReadVerifiedAsync(source, selection.Receipt, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!ChatCharacterReferencePolicy.MatchesNarrationRestore(owner, selection)) throw Invalid();
    }

    internal static async Task<Audio> ReadVerifiedCopyAsync(string managedRoot, Conversation owner,
        ChatCharacterReferencePolicy.NarrationCopy selection, CancellationToken ct)
    {
        return Parse(await ReadCopySourceAsync(managedRoot, owner, selection, ct).ConfigureAwait(false));
    }

    internal static async Task VerifyCopySourceAsync(string managedRoot, Conversation owner,
        ChatCharacterReferencePolicy.NarrationCopy selection, CancellationToken ct)
    {
        _ = await ReadCopySourceAsync(managedRoot, owner, selection, ct).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadCopySourceAsync(string managedRoot, Conversation owner,
        ChatCharacterReferencePolicy.NarrationCopy selection, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ChatCharacterReferencePolicy.MatchesNarrationCopy(owner, selection)) throw Invalid();
        string source = ScopedDirectory(managedRoot, selection.Source);
        byte[] bytes = await ReadVerifiedAsync(source, selection.Receipt, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!ChatCharacterReferencePolicy.MatchesNarrationCopy(owner, selection)) throw Invalid();
        return bytes;
    }

    internal static async Task<Audio> ReadVerifiedTrimAsync(string managedRoot, Conversation owner,
        ChatCharacterReferencePolicy.NarrationTarget target, ChatCharacterReferencePolicy.NarrationReplacement replacement,
        int milliseconds, CancellationToken ct, int? startMilliseconds = null, bool silence = false)
    {
        byte[] bytes = await ReadEditSourceAsync(managedRoot, owner, target, replacement, ct).ConfigureAwait(false);
        if (silence)
            return SilenceCanonicalRange(bytes, startMilliseconds ?? throw Invalid(), milliseconds, ct);
        return startMilliseconds is { } start ? TrimCanonicalRange(bytes, start, milliseconds, ct)
            : TrimCanonicalPrefix(bytes, milliseconds, ct);
    }

    internal static async Task VerifyEditSourceAsync(string managedRoot, Conversation owner,
        ChatCharacterReferencePolicy.NarrationTarget target, ChatCharacterReferencePolicy.NarrationReplacement replacement,
        CancellationToken ct)
    {
        _ = await ReadEditSourceAsync(managedRoot, owner, target, replacement, ct).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadEditSourceAsync(string managedRoot, Conversation owner,
        ChatCharacterReferencePolicy.NarrationTarget target, ChatCharacterReferencePolicy.NarrationReplacement replacement,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ChatCharacterReferencePolicy.MayWriteGeneratedNarration(owner, target, gaming: false, replacement))
            throw Invalid();
        string source = ScopedDirectory(managedRoot, target);
        byte[] bytes = await ReadVerifiedAsync(source, replacement.Receipt, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!ChatCharacterReferencePolicy.MayWriteGeneratedNarration(owner, target, gaming: false, replacement))
            throw Invalid();
        return bytes;
    }

    internal static async Task<Audio> ReadVerifiedGainAsync(string managedRoot, Conversation owner,
        ChatCharacterReferencePolicy.NarrationGain selection, CancellationToken ct)
    {
        byte[] bytes = await ReadGainSourceAsync(managedRoot, owner, selection, ct).ConfigureAwait(false);
        var result = await Task.Run(() => AttenuateCanonical(bytes, selection.Percent, ct), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!ChatCharacterReferencePolicy.MatchesNarrationGain(owner, selection, gaming: false)) throw Invalid();
        return result;
    }

    internal static async Task VerifyGainSourceAsync(string managedRoot, Conversation owner,
        ChatCharacterReferencePolicy.NarrationGain selection, CancellationToken ct)
    {
        _ = await ReadGainSourceAsync(managedRoot, owner, selection, ct).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadGainSourceAsync(string managedRoot, Conversation owner,
        ChatCharacterReferencePolicy.NarrationGain selection, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ChatCharacterReferencePolicy.MatchesNarrationGain(owner, selection, gaming: false)) throw Invalid();
        string source = ScopedDirectory(managedRoot, selection.Target);
        byte[] bytes = await ReadVerifiedAsync(source, selection.Replacement.Receipt, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!ChatCharacterReferencePolicy.MatchesNarrationGain(owner, selection, gaming: false)) throw Invalid();
        return bytes;
    }

    internal static Audio AttenuateCanonical(ReadOnlySpan<byte> original, int percent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (percent is < 1 or > 99 || !StoryCanonicalPcm.TryInspect(original, out var witness)) throw Invalid();

        byte[] copy = original.ToArray();
        bool changed = false;
        for (int offset = 44; offset < copy.Length; offset += 2)
        {
            if (((offset - 44) & 0x7fff) == 0) ct.ThrowIfCancellationRequested();
            Span<byte> field = copy.AsSpan(offset, 2);
            short value = BinaryPrimitives.ReadInt16LittleEndian(field);
            if (value == 0) continue;
            // Percent of PCM amplitude, rounded toward zero. Attenuation cannot clip,
            // exceed the original magnitude, change frame order, or alter the RIFF header.
            BinaryPrimitives.WriteInt16LittleEndian(field, (short)(value * percent / 100));
            changed = true;
        }
        ct.ThrowIfCancellationRequested();
        if (!changed) throw Invalid();
        return new(copy, witness.Frames, witness.Rate, witness.Channels);
    }

    internal const int ValidationSampleRate = 16_000;
    private const int GeneratedNarrationSampleRate = 24_000;
    private const int ValidationFilterScale = 1 << 20;
    private const int ValidationFilterRadius = 24;

    // Two normalized Q20 fractional-delay phases of a Blackman-windowed
    // sinc (7 kHz cutoff, 24 kHz source, support of 24 samples on either side).
    // Each phase sums to 2^20, preserving DC. Fixed coefficients and signed
    // integer rounding make the converter deterministic without runtime DSP.
    private static readonly int[] ValidationPhaseWhole =
    [
        0, -22, 48, 164, -390, -200, 1232, -482, -2349, 2708,
        2638, -6881, 0, 11958, -8013, -14548, 22763, 8684, -43031, 14468,
        64532, -73832, -81126, 320137, 611660, 320137, -81126, -73832, 64532, 14468,
        -43031, 8684, 22763, -14548, -8013, 11958, 0, -6881, 2638, 2708,
        -2349, -482, 1232, -200, -390, 164, 48, -22, 0,
    ];
    private static readonly int[] ValidationPhaseHalf =
    [
        0, -4, -20, 154, -43, -552, 599, 928, -2086, -422,
        4469, -2352, -6524, 8597, 5397, -18017, 3036, 27431, -23108, -29789,
        59366, 11416, -126664, 83815, 528661, 528661, 83815, -126664, 11416, 59366,
        -29789, -23108, 27431, 3036, -18017, 5397, 8597, -6524, -2352, 4469,
        -422, -2086, 928, 599, -552, -43, 154, -20, -4,
    ];

    internal static bool SupportsValidationSample(StoryNarrationReceipt? receipt) =>
        IsReceipt(receipt) && receipt is { SampleRate: ValidationSampleRate or GeneratedNarrationSampleRate, Channels: 1 }
        && receipt.Frames >= receipt.SampleRate;

    internal static int LastValidationSampleStart(StoryNarrationReceipt receipt) =>
        SupportsValidationSample(receipt) ? (receipt.Frames - receipt.SampleRate) / (receipt.SampleRate / 1000) : -1;

    internal static Audio ExtractValidationSample(ReadOnlySpan<byte> original, int startMilliseconds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (startMilliseconds < 0 || !StoryCanonicalPcm.TryInspect(original, out var witness)
            || witness.Rate is not (ValidationSampleRate or GeneratedNarrationSampleRate) || witness.Channels != 1)
            throw Invalid();
        int framesPerMillisecond = witness.Rate / 1000;
        if ((long)startMilliseconds * framesPerMillisecond + witness.Rate > witness.Frames)
            throw Invalid();

        // Each accepted source rate has an integral number of frames per
        // millisecond. Read exactly the selected second, excluding neighbors.
        int first = startMilliseconds * framesPerMillisecond;
        if (witness.Rate == ValidationSampleRate)
            return KeepFrames(original, first, ValidationSampleRate, ValidationSampleRate, 1, ct);
        return ResampleValidationSecond(original, first, ct);
    }

    private static Audio ResampleValidationSecond(ReadOnlySpan<byte> original, int first, CancellationToken ct)
    {
        ReadOnlySpan<byte> selected = original.Slice(44 + first * 2, GeneratedNarrationSampleRate * 2);
        byte[] output = new byte[44 + ValidationSampleRate * 2];
        original[..44].CopyTo(output);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4), (uint)output.Length - 8);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(24), ValidationSampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(28), ValidationSampleRate * 2);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(40), ValidationSampleRate * 2);
        for (int frame = 0; frame < ValidationSampleRate; frame++)
        {
            if ((frame & 255) == 0) ct.ThrowIfCancellationRequested();
            int center = frame * 3 / 2;
            int[] phase = (frame & 1) == 0 ? ValidationPhaseWhole : ValidationPhaseHalf;
            long accumulator = 0;
            for (int n = 0; n < phase.Length; n++)
            {
                // Extend the chosen edge sample, never read sound from before
                // or after the explicitly selected source second.
                int index = Math.Clamp(center + n - ValidationFilterRadius, 0, GeneratedNarrationSampleRate - 1);
                accumulator += (long)phase[n] * BinaryPrimitives.ReadInt16LittleEndian(selected.Slice(index * 2, 2));
            }
            long rounded = (accumulator + (accumulator < 0 ? -ValidationFilterScale / 2 : ValidationFilterScale / 2))
                / ValidationFilterScale;
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(44 + frame * 2), (short)Math.Clamp(rounded, short.MinValue, short.MaxValue));
        }
        ct.ThrowIfCancellationRequested();
        return new(output, ValidationSampleRate, ValidationSampleRate, 1);
    }

    internal static async Task<Audio> ReadValidationSampleAsync(string managedRoot, Conversation owner,
        ChatCharacterReferencePolicy.NarrationPickerSelection selection, int startMilliseconds,
        Func<bool> ownsView, CancellationToken ct)
    {
        bool Current() => ownsView() && ChatCharacterReferencePolicy.MatchesNarrationVerification(owner, selection);
        ct.ThrowIfCancellationRequested();
        if (!Current() || selection.Receipt is not { } receipt || !SupportsValidationSample(receipt))
            throw Invalid();
        byte[] original = await ReadVerifiedAsync(ScopedDirectory(managedRoot, selection.Target), receipt, ct);
        if (!Current()) throw Invalid();
        return ExtractValidationSample(original, startMilliseconds, ct);
    }

    internal readonly record struct PreviewRange(int StartMilliseconds, int EndMilliseconds)
    {
        internal static bool TryParse(string start, string end, StoryNarrationReceipt receipt, out PreviewRange range)
        {
            const System.Globalization.NumberStyles digits = System.Globalization.NumberStyles.None;
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            range = default;
            if (start.Length is < 1 or > 5 || end.Length is < 1 or > 5
                || start.Any(ch => ch is < '0' or > '9') || end.Any(ch => ch is < '0' or > '9')
                || !int.TryParse(start, digits, culture, out int first) || !int.TryParse(end, digits, culture, out int last))
                return false;
            range = new(first, last);
            return range.TryFrames(receipt, out _, out _);
        }

        internal bool TryFrames(StoryNarrationReceipt receipt, out int first, out int end)
        {
            first = end = 0;
            if (!IsReceipt(receipt) || StartMilliseconds < 0 || EndMilliseconds <= StartMilliseconds
                || EndMilliseconds > MaximumSeconds * 1000
                || (long)EndMilliseconds * receipt.SampleRate > (long)receipt.Frames * 1000)
                return false;
            // Do not play any frame which extends past either reviewed boundary.
            first = (int)(((long)StartMilliseconds * receipt.SampleRate + 999) / 1000);
            end = (int)((long)EndMilliseconds * receipt.SampleRate / 1000);
            return first < end;
        }
    }

    internal static async Task<byte[]> ReadPreviewRangeAsync(string managedRoot, Conversation owner,
        ChatCharacterReferencePolicy.NarrationPickerSelection selection, PreviewRange range,
        Func<bool> ownsView, CancellationToken ct)
    {
        bool Current() => ownsView() && ChatCharacterReferencePolicy.MatchesNarrationVerification(owner, selection);
        ct.ThrowIfCancellationRequested();
        if (!Current() || selection.Receipt is not { } receipt || !range.TryFrames(receipt, out int first, out int end))
            throw Invalid();
        byte[] source = await ReadVerifiedAsync(ScopedDirectory(managedRoot, selection.Target), receipt, ct);
        if (!Current()) throw Invalid();
        ct.ThrowIfCancellationRequested();
        // Copy whole original PCM frames into a transient WAV envelope; never resample or write source/copy.
        byte[] playback = first == 0 && end == receipt.Frames ? source
            : KeepFrames(source, first, end - first, receipt.SampleRate, receipt.Channels, ct).Bytes;
        if (!Current()) throw Invalid();
        ct.ThrowIfCancellationRequested();
        return playback;
    }

    internal static async Task<string> SaveValidationSampleCopyAsync(string folder, Audio sample,
        Func<bool> ownsView, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ownsView() || !StoryCanonicalPcm.TryInspect(sample.Bytes, out var pcm)
            || pcm is not { Rate: ValidationSampleRate, Channels: 1, Frames: ValidationSampleRate })
            throw Invalid();
        RequireLocalRoot(folder);
        RefuseRedirects(folder, allowMissing: false, isDirectory: true);
        string path = Path.Combine(folder, $"parux-validation-speech-{Guid.NewGuid():N}.wav");
        string temporary = path + ".partial";
        bool created = false;
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                created = true;
                await file.WriteAsync(sample.Bytes.AsMemory(), ct);
                file.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            if (!ownsView()) throw Invalid();
            RefuseRedirects(folder, allowMissing: false, isDirectory: true);
            byte[] readBack = await ReadBoundedAsync(temporary, sample.Bytes.Length, ct);
            if (!readBack.AsSpan().SequenceEqual(sample.Bytes) || !ownsView()) throw Invalid();
            ct.ThrowIfCancellationRequested();
            RefuseRedirects(folder, allowMissing: false, isDirectory: true);
            if (!ownsView()) throw Invalid();
            File.Move(temporary, path, overwrite: false);
            created = false;
            return Path.GetFileName(path);
        }
        finally
        {
            if (created) { try { RefuseRedirects(folder, false, true); File.Delete(temporary); } catch { } }
        }
    }

    internal static Audio TrimCanonicalPrefix(ReadOnlySpan<byte> original, int milliseconds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (milliseconds is <= 0 or >= MaximumSeconds * 1000
            || !StoryCanonicalPcm.TryInspect(original, out var witness)) throw Invalid();
        int frames = (int)((long)milliseconds * witness.Rate / 1000);
        if (frames < 1 || frames >= witness.Frames) throw Invalid();
        return KeepFrames(original, 0, frames, witness.Rate, witness.Channels, ct);
    }

    internal static Audio TrimCanonicalRange(ReadOnlySpan<byte> original, int startMilliseconds,
        int endMilliseconds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (startMilliseconds < 0 || endMilliseconds <= startMilliseconds
            || endMilliseconds > MaximumSeconds * 1000
            || !StoryCanonicalPcm.TryInspect(original, out var witness)
            || (long)endMilliseconds * witness.Rate > (long)witness.Frames * 1000)
            throw Invalid();

        // Take only frames wholly inside the requested interval.
        int first = (int)(((long)startMilliseconds * witness.Rate + 999) / 1000);
        int end = (int)((long)endMilliseconds * witness.Rate / 1000);
        if (first >= end || (first == 0 && end == witness.Frames)) throw Invalid();
        return KeepFrames(original, first, end - first, witness.Rate, witness.Channels, ct);
    }

    internal static Audio SilenceCanonicalRange(ReadOnlySpan<byte> original, int startMilliseconds,
        int endMilliseconds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (startMilliseconds < 0 || endMilliseconds <= startMilliseconds
            || endMilliseconds > MaximumSeconds * 1000
            || !StoryCanonicalPcm.TryInspect(original, out var witness)
            || (long)endMilliseconds * witness.Rate > (long)witness.Frames * 1000)
            throw Invalid();

        // Only complete frames inside the interval are zeroed. Duration and
        // the caller-owned original bytes are unchanged.
        int first = (int)(((long)startMilliseconds * witness.Rate + 999) / 1000);
        int end = (int)((long)endMilliseconds * witness.Rate / 1000);
        if (first >= end) throw Invalid();
        int alignment = witness.Channels * 2;
        int offset = checked(44 + first * alignment);
        int length = checked((end - first) * alignment);
        if (original.Slice(offset, length).IndexOfAnyExcept((byte)0) < 0) throw Invalid();
        byte[] result = original.ToArray();
        result.AsSpan(offset, length).Clear();
        ct.ThrowIfCancellationRequested();
        return new(result, witness.Frames, witness.Rate, witness.Channels);
    }

    internal static async Task<Audio> ReadVerifiedDelayAsync(string managedRoot, Conversation owner,
        ChatCharacterReferencePolicy.NarrationDelay selection, CancellationToken ct)
    {
        if (!ChatCharacterReferencePolicy.MatchesNarrationDelay(owner, selection, gaming: false)) throw Invalid();
        byte[] bytes = await ReadEditSourceAsync(managedRoot, owner, selection.Target, selection.Replacement, ct).ConfigureAwait(false);
        var delayed = DelayCanonical(bytes, selection.Milliseconds, ct);
        if (!ChatCharacterReferencePolicy.MatchesNarrationDelay(owner, selection, gaming: false)) throw Invalid();
        return delayed;
    }

    internal static Audio DelayCanonical(ReadOnlySpan<byte> original, int milliseconds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (milliseconds is <= 0 or > MaximumSeconds * 1000 || !StoryCanonicalPcm.TryInspect(original, out var witness))
            throw Invalid();

        // Start on the first complete frame not earlier than the requested delay.
        int padding = (int)(((long)milliseconds * witness.Rate + 999) / 1000);
        int frames = checked(witness.Frames + padding);
        if (frames > witness.Rate * MaximumSeconds) throw Invalid();
        int alignment = witness.Channels * 2;
        int pcmBytes = frames * alignment;
        var result = new byte[44 + pcmBytes];
        original[..44].CopyTo(result);
        original[44..].CopyTo(result.AsSpan(44 + padding * alignment));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), (uint)result.Length - 8);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(40, 4), (uint)pcmBytes);
        ct.ThrowIfCancellationRequested();
        return new(result, frames, witness.Rate, witness.Channels);
    }

    private static Audio KeepFrames(ReadOnlySpan<byte> original, int first, int frames, int rate, int channels,
        CancellationToken ct)
    {
        int alignment = channels * 2;
        int bytes = checked(frames * alignment);
        byte[] trimmed = new byte[44 + bytes];
        original[..44].CopyTo(trimmed);
        original.Slice(checked(44 + first * alignment), bytes).CopyTo(trimmed.AsSpan(44));
        BinaryPrimitives.WriteUInt32LittleEndian(trimmed.AsSpan(4, 4), (uint)trimmed.Length - 8);
        BinaryPrimitives.WriteUInt32LittleEndian(trimmed.AsSpan(40, 4), (uint)bytes);
        ct.ThrowIfCancellationRequested();
        return new(trimmed, frames, rate, channels);
    }

    internal readonly record struct SignalInspection(int PeakMagnitude, int FullScaleSampleCount, int Frames, int Rate,
        (int FirstFrame, int EndFrameExclusive)? NonZeroSpan)
    {
        internal double? PeakDbfs => PeakMagnitude == 0 ? null : 20 * Math.Log10(PeakMagnitude / 32768d);
        internal int? LeadingZeroFrames => NonZeroSpan?.FirstFrame;
        internal int? TrailingZeroFrames => NonZeroSpan is { } span ? Frames - span.EndFrameExclusive : null;
        internal double Seconds(int frames) => (double)frames / Rate;
    }

    /// <summary>Inspect all channels without playback or modifying the canonical PCM bytes. Digital zero is not audible silence.</summary>
    internal static SignalInspection InspectSignal(ReadOnlySpan<byte> original, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!StoryCanonicalPcm.TryInspect(original, out var pcm)) throw Invalid();
        int peak = 0, extrema = 0, first = -1, end = 0, offset = 44;
        for (int frame = 0; frame < pcm.Frames; frame++)
        {
            if ((frame & 8191) == 0) ct.ThrowIfCancellationRequested();
            bool nonzero = false;
            for (int channel = 0; channel < pcm.Channels; channel++, offset += 2)
            {
                int sample = BinaryPrimitives.ReadInt16LittleEndian(original.Slice(offset, 2));
                peak = Math.Max(peak, Math.Abs(sample));
                if (sample is short.MinValue or short.MaxValue) extrema++;
                nonzero |= sample != 0;
            }
            if (!nonzero) continue;
            if (first < 0) first = frame;
            end = frame + 1;
        }
        ct.ThrowIfCancellationRequested();
        return new(peak, extrema, pcm.Frames, pcm.Rate, first < 0 ? null : (first, end));
    }

    internal static async Task<FileStream> HoldVerifiedEditSourceAsync(string folder,
        StoryNarrationReceipt receipt, CancellationToken ct)
    {
        if (!IsReceipt(receipt)) throw Invalid();
        string path = ManagedFile(folder, receipt.AssetId);
        FileStream held = OpenOrdinaryWindowsStageRead(path);
        try
        {
            if (held.Length != receipt.SizeBytes
                || !CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(held, ct), Convert.FromHexString(receipt.Sha256)))
                throw Invalid();
            DocumentFileIntake.VerifyWindowsHandle(held.SafeFileHandle, path);
            return held;
        }
        catch
        {
            await held.DisposeAsync();
            throw;
        }
    }

    internal static void VerifyHeldEditSource(string folder, StoryNarrationReceipt receipt, FileStream held) =>
        DocumentFileIntake.VerifyWindowsHandle(held.SafeFileHandle, ManagedFile(folder, receipt.AssetId));

    internal static async Task<byte[]> ReadVerifiedAsync(string managedRoot, StoryNarrationReceipt receipt, CancellationToken ct)
    {
        if (!IsReceipt(receipt)) throw Invalid();
        RequireLocalRoot(managedRoot);
        byte[] bytes = await ReadBoundedAsync(ManagedFile(managedRoot, receipt.AssetId), receipt.SizeBytes, ct).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(receipt.Sha256))) throw Invalid();
        if (!StoryCanonicalPcm.TryInspect(bytes, out var audio)
            || audio.Frames != receipt.Frames || audio.Rate != receipt.SampleRate || audio.Channels != receipt.Channels)
            throw Invalid();
        return bytes; // playback uses these exact held bytes, never reopens a path
    }

    private static void ProtectManagedRoot(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            SecurityIdentifier me = identity.User ?? throw new UnauthorizedAccessException("No current-user SID.");
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            foreach (SecurityIdentifier sid in new[] { me, system })
                acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(path).SetAccessControl(acl);
        }
        else
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void RequireLocalRoot(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.StartsWith("//", StringComparison.Ordinal) || (OperatingSystem.IsWindows()
                && new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed))
            throw Invalid();
    }

    private static string ManagedFile(string folder, string id) =>
        Path.Combine(folder, GuidComponent(id) + ".wav");

    private static string GuidComponent(string id) =>
        Guid.TryParseExact(id, "N", out Guid parsed) && parsed != Guid.Empty ? parsed.ToString("N") : throw Invalid();

    private static async Task<byte[]> ReadBoundedAsync(string path, long? expected, CancellationToken ct)
    {
        RefuseRedirects(path, allowMissing: false, isDirectory: false);
        await using FileStream file = OperatingSystem.IsWindows()
            ? OpenVerifiedWindowsReadHandle(Path.GetFullPath(path))
            : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        long length = file.Length;
        if (length is < MinimumBytes or > MaximumBytes || (expected.HasValue && expected.Value != length)) throw Invalid();
        byte[] bytes = new byte[(int)length];
        await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (await file.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0) throw Invalid();
        return bytes;
    }

    // A bounded observation, not a lease on the directory or its ancestors.
    internal static void RequireOrdinaryWindowsStagePath(string path, bool directory)
    {
        if (!OperatingSystem.IsWindows() || !IsOrdinaryDosPath(path) || !Path.IsPathFullyQualified(path)
            || !string.Equals(Path.GetFullPath(path), path, StringComparison.Ordinal)
            || new DriveInfo(path[..3]).DriveType != DriveType.Fixed) throw Invalid();
        RefuseRedirects(path, allowMissing: false, isDirectory: directory);
    }

    internal static FileStream OpenOrdinaryWindowsStageRead(string path)
    {
        RequireOrdinaryWindowsStagePath(path, directory: false);
        return OpenVerifiedWindowsReadHandle(path);
    }

    private static FileStream OpenVerifiedWindowsReadHandle(string expected)
    {
        const uint genericRead = 0x80000000, shareRead = 1, openExisting = 3;
        const uint openReparsePoint = 0x00200000, openNoRecall = 0x00100000, sequentialScan = 0x08000000;
        SafeFileHandle handle = CreateFileW(expected, genericRead, shareRead, IntPtr.Zero, openExisting,
            openReparsePoint | openNoRecall | sequentialScan, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || GetFileType(handle) != 1 /* FILE_TYPE_DISK */
                || !GetFileInformationByHandleEx(handle, 9 /* FileAttributeTagInfo */, out FileAttributeTagInfo info, 8)
                || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline
                    | FileAttributes.Device | RecallAttributes)) != 0)
                throw Invalid();

            // FILE_NAME_NORMALIZED | VOLUME_NAME_DOS. An intermediate reparse point may already
            // have influenced the open, but do not read payload unless the exact resulting disk path matches.
            var final = new StringBuilder(32_768);
            uint count = GetFinalPathNameByHandleW(handle, final, (uint)final.Capacity, 0);
            if (count == 0 || count >= final.Capacity || count != final.Length || !MatchesWindowsFinalPath(expected, final.ToString())
                || new DriveInfo(expected[..3]).DriveType != DriveType.Fixed)
                throw Invalid();

            // The very same handle stays live, with no write/delete sharing, until verification/read completes.
            var stream = new FileStream(handle, FileAccess.Read, 64 * 1024, isAsync: false);
            handle = null!; // FileStream now owns the handle.
            return stream;
        }
        finally { handle?.Dispose(); }
    }

    /// <summary>Allow only the ordinary DOS form of the exact approved path, ignoring drive-letter case only.</summary>
    internal static bool MatchesWindowsFinalPath(string expected, string actual)
    {
        const string prefix = @"\\?\";
        if (!actual.StartsWith(prefix, StringComparison.Ordinal)) return false;
        ReadOnlySpan<char> reported = actual.AsSpan(prefix.Length);
        ReadOnlySpan<char> requested = expected.AsSpan();
        return IsOrdinaryDosPath(reported) && IsOrdinaryDosPath(requested)
            && char.ToUpperInvariant(reported[0]) == char.ToUpperInvariant(requested[0])
            && reported[1..].SequenceEqual(requested[1..]);
    }

    private static bool IsOrdinaryDosPath(ReadOnlySpan<char> value)
    {
        if (value.Length < 4 || !char.IsAsciiLetter(value[0]) || value[1] != ':' || value[2] != '\\'
            || value[3..].IndexOfAny(':', '/', '\0') >= 0)
            return false;
        ReadOnlySpan<char> remaining = value[3..];
        while (!remaining.IsEmpty)
        {
            int slash = remaining.IndexOf('\\');
            ReadOnlySpan<char> segment = slash < 0 ? remaining : remaining[..slash];
            if (segment.IsEmpty || segment[^1] is ' ' or '.') return false;
            if (slash < 0) return true;
            remaining = remaining[(slash + 1)..];
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        public FileAttributes Attributes;
        public uint ReparseTag;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle file);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileAttributeTagInfo information, uint bufferSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder finalName, uint characterCapacity, uint flags);

    private static void RefuseRedirects(string path, bool allowMissing, bool isDirectory)
    {
        // Also refuse files needing cloud/remote recall; no implicit network or filesystem indirection.
        for (string? item = Path.GetFullPath(path); !string.IsNullOrEmpty(item); item = Path.GetDirectoryName(item))
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(item);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | RecallAttributes)) != 0
                    || attributes.HasFlag(FileAttributes.Directory) != isDirectory) throw Invalid();
            }
            catch (Exception ex) when (allowMissing && (ex is FileNotFoundException or DirectoryNotFoundException)) { }
            isDirectory = true;
        }
    }

    private static ushort U16(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset, 2));
    private static uint U32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset, 4));
    private static InvalidDataException Invalid() => new("Unsupported, unavailable or changed narration WAV.");
}
