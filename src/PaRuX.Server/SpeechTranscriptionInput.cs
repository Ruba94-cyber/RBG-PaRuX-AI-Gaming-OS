using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Validates an incoming audio upload before preparing a local worker.</summary>
internal static class SpeechTranscriptionInput
{
    internal static byte[] Decode(string? encoded, CancellationToken ct, int maximumBytes = LocalTranscriptionUpload.MaximumBytes)
    {
        ct.ThrowIfCancellationRequested();
        if (maximumBytes is < 1 or > LocalTranscriptionUpload.MaximumBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        if (encoded is null || encoded.Length == 0) throw new InvalidDataException("audioBase64 is required.");
        int encodedLimit = (maximumBytes + 2) / 3 * 4;
        if (encoded.Length > encodedLimit)
            throw new InvalidDataException("The selected audio exceeds the local transcription upload limit.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new InvalidDataException("audioBase64 is not valid Base64 audio data."); }
        if (bytes.Length == 0) throw new InvalidDataException("audioBase64 decoded to an empty audio payload.");
        if (bytes.Length > maximumBytes)
            throw new InvalidDataException("The selected audio exceeds the local transcription upload limit.");
        ct.ThrowIfCancellationRequested();
        return bytes;
    }

    internal static Task<T> StageForLocalWorkerAsync<T>(string path, byte[] audio, Func<Task<T>> consume, CancellationToken ct) =>
        StageForLocalWorkerAsync(path, OpenOwnedStage, DiscardOwnedIncompleteStage,
            (file, token) => file.WriteAsync(audio.AsMemory(), token), consume, ct);

    internal static async Task<T> StageForLocalWorkerAsync<T>(string path, Func<string, FileStream> open,
        Action<FileStream> discardIncomplete, Func<FileStream, CancellationToken, ValueTask> write,
        Func<Task<T>> consume, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        bool staged = false;
        try
        {
            await using (FileStream held = open(path))
            {
                try
                {
                    await write(held, ct).ConfigureAwait(false);
                    await held.FlushAsync(ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    staged = true;
                }
                finally
                {
                    if (!staged)
                    {
                        try { discardIncomplete(held); }
                        catch { /* Never rebind to the path or mask the staging failure. */ }
                    }
                }
            }

            ct.ThrowIfCancellationRequested();
            return await consume().ConfigureAwait(false);
        }
        finally
        {
            // Once successfully flushed and handed off, keep the existing
            // worker-path cleanup. A partially staged file is never removed
            // by filename, including when exclusive creation itself failed.
            if (staged) { try { File.Delete(path); } catch { } }
        }
    }

    private static FileStream OpenOwnedStage(string path)
    {
        const int buffer = 64 * 1024;
        if (!OperatingSystem.IsWindows())
            return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

        const uint genericWrite = 0x40000000, delete = 0x00010000, createNew = 1;
        const uint openReparsePoint = 0x00200000, openNoRecall = 0x00100000, sequentialScan = 0x08000000;
        SafeFileHandle handle = CreateFileW(path, genericWrite | delete, 0, IntPtr.Zero, createNew,
            openReparsePoint | openNoRecall | sequentialScan, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid) throw new IOException("Could not create a new local transcription staging file.");
            var file = new FileStream(handle, FileAccess.Write, buffer, isAsync: false);
            handle = null!; // The stream owns the exclusive handle.
            return file;
        }
        finally
        {
            try
            {
                if (handle is { IsInvalid: false }) TryMarkForDeletion(handle);
            }
            catch { /* Do not replace the original open error. */ }
            finally { handle?.Dispose(); }
        }
    }

    private static void DiscardOwnedIncompleteStage(FileStream file)
    {
        // The Windows handle was created with DELETE and no sharing. On an
        // unsupported host keep the incomplete file rather than deleting an
        // object that may have appeared at that name after staging started.
        if (OperatingSystem.IsWindows()) TryMarkForDeletion(file.SafeFileHandle);
    }

    private static void TryMarkForDeletion(SafeFileHandle handle) =>
        _ = SetFileInformationByHandle(handle, 4 /* FileDispositionInfo */, [1], 1);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, byte[] data, uint length);
}
