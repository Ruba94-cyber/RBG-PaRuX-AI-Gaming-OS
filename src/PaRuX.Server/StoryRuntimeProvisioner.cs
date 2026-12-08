using PaRuX.Contracts;

namespace PaRuX.Server;

// The only installation input is an owner-selected offline wheel stream, not a path/URL/command.
internal static class StoryRuntimeProvisioner
{
    internal const string WheelName = "story-runtime.whl";
    internal const string BinaryName = "ffmpeg.exe";
    internal const string Version = StoryEncoderRelease.Version;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string ManagedDirectory => Path.Combine(PaRuXDataRoot.Path, "ai-runtimes", "story-ffmpeg");
    internal static string CurrentVersionDirectory => Path.Combine(ManagedDirectory, Version);

    internal static Task<bool> ProvisionAsync(Stream source, CancellationToken ct)
    {
        var gaming = GamingChildGate.Ambient;
        return gaming == null ? ProvisionAsync(source, ManagedDirectory, StoryManagedFfmpeg.Release, ct)
            : gaming.RunAsync(ct, (linked, _) => ProvisionAsync(source, ManagedDirectory, StoryManagedFfmpeg.Release, linked));
    }

    internal static async Task<bool> ProvisionAsync(Stream source, string managedDirectory, StoryWheelPin pin, CancellationToken ct)
    {
        if (!await Gate.WaitAsync(0, ct).ConfigureAwait(false))
            throw new InvalidOperationException("The story runtime is already being provisioned.");
        string? staged = null;
        try
        {
            if (!Path.IsPathFullyQualified(managedDirectory) || managedDirectory.StartsWith(@"\\", StringComparison.Ordinal)
                || managedDirectory.StartsWith("//", StringComparison.Ordinal))
                throw new InvalidDataException("Story provisioning requires local managed storage.");
            StoryClipAssembler.RefuseRedirects(managedDirectory, allowMissing: true);
            Directory.CreateDirectory(managedDirectory);
            StoryClipAssembler.RefuseRedirects(managedDirectory, allowMissing: false);

            string installed = Path.Combine(managedDirectory, Version);
            if (Directory.Exists(installed))
            {
                using var existing = await StoryManagedFfmpeg.ResolveProvisionedAsync(installed, pin, ct).ConfigureAwait(false);
                if (existing == null)
                    throw new InvalidDataException("The managed story runtime is inconsistent; it was not overwritten.");
                return false;
            }

            staged = StoryClipAssembler.CreatePrivateWorkDirectory(managedDirectory);
            string archive = Path.Combine(staged, WheelName);
            await using (var file = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                byte[] buffer = new byte[64 * 1024];
                long total = 0;
                while (true)
                {
                    int read = await source.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                    if (read == 0) break;
                    total += read;
                    if (total > pin.PackageBytes || total > StoryManagedFfmpeg.MaximumWheelBytes)
                        throw new InvalidDataException("The selected story runtime package is too large.");
                    await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
                file.Flush(flushToDisk: true);
            }
            string destination = Path.Combine(staged, BinaryName);
            await using (var binary = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (!await StoryManagedFfmpeg.VerifyWheelAsync(archive, pin, ct, binary).ConfigureAwait(false))
                    throw new InvalidDataException("The selected wheel does not match the reviewed Story encoder release.");
                binary.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            Directory.Move(staged, installed); // same volume; never replace an active runtime
            staged = null;
            return true;
        }
        finally
        {
            if (staged != null) StoryAssemblyOutput.RemoveWorkspace(staged);
            Gate.Release();
        }
    }
}
