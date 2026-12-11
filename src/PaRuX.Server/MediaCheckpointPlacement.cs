using System.Security.Cryptography;

namespace PaRuX.Server;

/// <summary>Puts a finished checkpoint download into ComfyUI's model folder without ever leaving a truncated file under its final name.</summary>
internal static class MediaCheckpointPlacement
{
    /// <summary>Returns false only when a file is absent. Existing bytes that do not match the pin are never reused.</summary>
    internal static Task<bool> IsVerifiedFilePresentAsync(string path, long expectedSize, string sha256, CancellationToken ct) =>
        VerifyCopyAsync(path, expectedSize, sha256, ct, verifyStructure: null);

    // Guided activation keeps the exact verified ordinary read handle open while saving the override.
    // This is a point-in-time proof; it does not lease the runtime's later open.
    internal static async Task<FileStream?> OpenVerifiedFileAsync(string path, long expectedSize, string sha256,
        CancellationToken ct, Action<Stream>? verifyStructure = null, bool requireOrdinaryLocalFile = false)
    {
        if (expectedSize <= 0 || !VerifiedDownload.IsValidSha256(sha256))
            throw new InvalidDataException("A positive pinned size and SHA-256 are required.");
        ct.ThrowIfCancellationRequested();

        FileStream? input = null;
        try
        {
            try
            {
                if ((verifyStructure is not null || requireOrdinaryLocalFile)
                    && !GuidedMediaCheckpointIdentity.IsOrdinaryLocalFile(path))
                    throw new InvalidDataException("The reviewed checkpoint is not an ordinary local file.");
                input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }

            if (input.Length != expectedSize)
                throw new IOException("An existing checkpoint has a different size and was left unchanged.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await ReadPinnedBytesAsync(input, null, hash, expectedSize, ct);
            if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(sha256)))
                throw new IOException("An existing checkpoint does not match the pinned SHA-256 and was left unchanged.");
            ct.ThrowIfCancellationRequested();
            if (verifyStructure is not null)
            {
                input.Position = 0;
                verifyStructure(input);
                ct.ThrowIfCancellationRequested();
            }
            FileStream lease = input;
            input = null;
            return lease;
        }
        finally
        {
            if (input is not null) await input.DisposeAsync();
        }
    }

    /// <summary>Publishes an exact copy through a unique sibling. Neither a source of unknown ownership nor
    /// any existing destination is replaced or deleted.</summary>
    internal static async Task CopyVerifiedIntoPlaceAsync(string source, string destination, long expectedSize, string sha256,
        CancellationToken ct, Action<Stream>? verifyStructure = null)
    {
        if (await VerifyCopyAsync(destination, expectedSize, sha256, ct, verifyStructure)) return;
        if (verifyStructure is not null && !GuidedMediaCheckpointIdentity.IsOrdinaryLocalFile(source))
            throw new InvalidDataException("The staged checkpoint is not an ordinary local file.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string part = destination + "." + Guid.NewGuid().ToString("N") + ".part";
        bool ownsPart = false;
        try
        {
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (input.Length != expectedSize)
                    throw new IOException("The staged checkpoint has a different size and was left unchanged.");
                await using var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous);
                ownsPart = true;
                await ReadPinnedBytesAsync(input, output, null, expectedSize, ct);
                await output.FlushAsync(ct);
            }
            if (!await VerifyCopyAsync(part, expectedSize, sha256, ct, verifyStructure))
                throw new IOException("The staged checkpoint copy disappeared before placement.");
            ct.ThrowIfCancellationRequested();
            File.Move(part, destination, overwrite: false);
        }
        finally
        {
            if (ownsPart)
            {
                try { File.Delete(part); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
    private static async Task<bool> VerifyCopyAsync(string path, long expectedSize, string sha256, CancellationToken ct,
        Action<Stream>? verifyStructure)
    {
        await using FileStream? verified = await OpenVerifiedFileAsync(path, expectedSize, sha256, ct, verifyStructure);
        return verified is not null;
    }

    private static async Task ReadPinnedBytesAsync(Stream input, Stream? output, IncrementalHash? hash, long remaining, CancellationToken ct)
    {
        var buffer = new byte[128 * 1024];
        while (remaining > 0)
        {
            int read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct);
            if (read == 0) throw new IOException("The checkpoint ended before its pinned size.");
            if (output is not null) await output.WriteAsync(buffer.AsMemory(0, read), ct);
            hash?.AppendData(buffer, 0, read);
            remaining -= read;
        }
        if (await input.ReadAsync(buffer.AsMemory(0, 1), ct) != 0)
            throw new IOException("The checkpoint exceeded its pinned size.");
    }

    /// <summary>The ComfyUI model folder a media file of this kind belongs in. A main model ("checkpoint", "diffusion_model", "unet") is decided
    /// by its family (use <see cref="MediaCheckpointResolution.DestinationFolderFor"/> for a file); companions follow the registry folders.</summary>
    internal static string? ComfyFolderForKind(string? kind) => kind?.Trim().ToLowerInvariant() switch
    {
        "checkpoint" or "checkpoints" or "ckpt" => "checkpoints",
        "diffusion_model" or "diffusion_models" or "unet" => "diffusion_models",
        "vae" => "vae",
        "text_encoder" or "text_encoders" or "clip" => "text_encoders",
        "lora" or "loras" => "loras",
        _ => null
    };

    /// <summary>Places a staged main-model checkpoint (.safetensors or diffusion .gguf) into the ComfyUI folder its family needs.
    /// Never replaces a different file already at the destination and never touches non-media chat .gguf files.
    /// With <paramref name="keepSource"/> the source stays (a copy) so a file the user manages is never removed.</summary>
    internal static MediaPlacementResult PlaceMainModel(string stagedPath, bool keepSource = false,
        bool forceMediaPlacement = false, Action<string>? beforePublishForTests = null)
    {
        string name = Path.GetFileName(stagedPath);
        bool isSafetensors = name.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase);
        bool isGguf = name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);
        if ((!isSafetensors && !isGguf) || !File.Exists(stagedPath))
            return new MediaPlacementResult(MediaPlacementOutcome.NotApplicable, stagedPath, "Not a .safetensors or .gguf media checkpoint on disk; left where it is.");
        if (isGguf && !forceMediaPlacement)
        {
            MediaFamilyDetection ggufDetection = MediaFamilyDetector.DetectFile(stagedPath, MediaCompanionRegistry.Shipped);
            if (ggufDetection.FamilyId is null)
                return new MediaPlacementResult(MediaPlacementOutcome.NotApplicable, stagedPath, "Not a diffusion .gguf media checkpoint; left where it is.");
        }
        if (!Directory.Exists(LocalAiPaths.ComfyApp))
            return new MediaPlacementResult(MediaPlacementOutcome.Deferred, stagedPath,
                "ComfyUI is not installed yet, so " + name + " stays in the model folder and moves into ComfyUI when you install it.");

        string destination = Path.Combine(MediaCheckpointResolution.DestinationFolderFor(stagedPath), name);
        long size = new FileInfo(stagedPath).Length;
        if (File.Exists(destination))
        {
            return new FileInfo(destination).Length == size
                ? new MediaPlacementResult(MediaPlacementOutcome.AlreadyInPlace, destination, name + " is already installed in ComfyUI; the copy in the model folder was left untouched.")
                : new MediaPlacementResult(MediaPlacementOutcome.Failed, stagedPath,
                    "A different " + name + " is already in " + Path.GetFileName(Path.GetDirectoryName(destination)) + "; it was not replaced. Rename or remove one of them.");
        }
        string part = destination + "." + Guid.NewGuid().ToString("N") + ".part";
        bool ownsPart = false;
        try
        {
            long expectedBytes = new FileInfo(stagedPath).Length;
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (keepSource)
            {
                using var input = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                ownsPart = true;
                input.CopyTo(output);
            }
            else
            {
                File.Move(stagedPath, part, overwrite: false);
                ownsPart = true;
            }
            if (new FileInfo(part).Length != expectedBytes)
                throw new IOException("The staged checkpoint has a different size.");
            beforePublishForTests?.Invoke(destination);
            File.Move(part, destination, overwrite: false);
            return new MediaPlacementResult(keepSource ? MediaPlacementOutcome.Copied : MediaPlacementOutcome.Placed,
                destination, name + (keepSource ? " was copied into ComfyUI " : " was moved into ComfyUI ") + Path.GetFileName(Path.GetDirectoryName(destination)) + ".");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (ownsPart)
            {
                try
                {
                    if (keepSource) File.Delete(part);
                    else File.Move(part, stagedPath, overwrite: false);
                }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
                {
                    return new MediaPlacementResult(MediaPlacementOutcome.RecoveryRequired, part,
                        "The checkpoint was not placed. " + Path.GetFileName(part)
                        + " was left in the media model folder for recovery. No existing file was replaced.");
                }
            }
            return new MediaPlacementResult(MediaPlacementOutcome.Failed, stagedPath,
                "Could not place " + name + "; no existing file was replaced. " + ex.Message);
        }
    }

    /// <summary>For duplicate activation, prove both complete files match and hold their read handles through selection.
    /// On Windows FileShare.Read prevents replacement or writes through ordinary Win32 opens while the lease is held.
    /// This does not pin a separate later runtime open or claim a cross-platform mandatory lock.</summary>
    internal static async Task<IDisposable?> HoldMatchingActivationCopiesAsync(
        string staged, string installed, CancellationToken ct)
    {
        FileStream? first = null;
        FileStream? second = null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            ct.ThrowIfCancellationRequested();
            const FileAttributes notLocal = FileAttributes.ReparsePoint | FileAttributes.Offline
                | (FileAttributes)0x40000 | (FileAttributes)0x400000;
            if ((File.GetAttributes(staged) & notLocal) != 0 || (File.GetAttributes(installed) & notLocal) != 0)
                return null;
            first = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            second = new FileStream(installed, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            long length = first.Length;
            if (length <= 0 || length > MediaDiscoveryPolicy.MaxFileBytes || second.Length != length)
                return null;
            using var firstHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var secondHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await ReadPinnedBytesAsync(first, null, firstHash, length, limit.Token).ConfigureAwait(false);
            await ReadPinnedBytesAsync(second, null, secondHash, length, limit.Token).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(firstHash.GetHashAndReset(), secondHash.GetHashAndReset()))
                return null;
            ct.ThrowIfCancellationRequested();
            var lease = new MatchingActivationCopies(first, second);
            first = second = null;
            return lease;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            second?.Dispose();
            first?.Dispose();
        }
    }

    private sealed class MatchingActivationCopies(FileStream staged, FileStream installed) : IDisposable
    {
        public void Dispose()
        {
            try { installed.Dispose(); }
            finally { staged.Dispose(); }
        }
    }

    /// <summary>The installed path to activate for a file name: the text-model folder copy (not yet placed), otherwise the main-model copy
    /// already in ComfyUI. Null when neither exists.</summary>
    internal static string? FindActivationSource(string fileName)
    {
        string staged = Path.Combine(ModelDownloadService.ModelsDirectory, fileName);
        if (File.Exists(staged)) return staged;
        string installed = LocalAiPaths.MainModelPath(fileName);
        return File.Exists(installed) ? installed : null;
    }
}

internal enum MediaPlacementOutcome { Placed, Copied, AlreadyInPlace, Deferred, NotApplicable, Failed, RecoveryRequired }

internal sealed record MediaPlacementResult(MediaPlacementOutcome Outcome, string Path, string Message)
{
    internal bool Installed => Outcome is MediaPlacementOutcome.Placed or MediaPlacementOutcome.Copied or MediaPlacementOutcome.AlreadyInPlace;
}
