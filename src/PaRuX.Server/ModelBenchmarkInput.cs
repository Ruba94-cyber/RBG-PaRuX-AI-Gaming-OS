using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>Enqueue-time observations of the files a benchmark intends to open. Metadata and
/// a held Windows read share detect ordinary replacement; neither is a cryptographic file ID.</summary>
internal sealed class ModelBenchmarkInput
{
    internal const string ChangedMessage = "The selected model files changed or could not be verified. Queue a new benchmark for the current files.";
    private const int MaxParts = 64;
    private readonly string _entry;
    private readonly Snapshot[] _members;

    private ModelBenchmarkInput(string entry, Snapshot[] members)
    {
        _entry = entry;
        _members = members;
    }

    private readonly record struct Snapshot(string Path, long Size, DateTime WriteUtc, DateTime CreatedUtc)
    {
        internal bool Matches(FileStream read) => read.Length == Size
            && File.GetLastWriteTimeUtc(read.SafeFileHandle) == WriteUtc
            && File.GetCreationTimeUtc(read.SafeFileHandle) == CreatedUtc;
    }

    internal static ModelBenchmarkInput Capture(string entry)
    {
        try
        {
            string directory = Path.GetDirectoryName(entry)!;
            for (DirectoryInfo? parent = new(directory); parent is not null; parent = parent.Parent)
                if (!parent.Exists || parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException(ChangedMessage);
            string[] paths = [entry];
            if (GgufFileNaming.TryParseSplitPart(entry, out var split))
            {
                if (split.Index != 1 || split.Total > MaxParts)
                    throw new InvalidDataException("A benchmark needs the first part of a complete split GGUF set with at most 64 parts.");

                var siblings = Directory.EnumerateFiles(directory)
                    .Where(path => GgufFileNaming.TryParseSplitPart(path, out var part)
                        && part.Total == split.Total
                        && string.Equals(part.SetKey, split.SetKey, StringComparison.OrdinalIgnoreCase))
                    .Take(split.Total + 1)
                    .Select(path => new GgufSplitSetGrouper.Entry(Path.GetFileName(path), 0, null));
                var groups = GgufSplitSetGrouper.Group(siblings);
                if (groups.Count != 1 || !groups[0].Complete
                    || !string.Equals(groups[0].Parts[0].Path, Path.GetFileName(entry), StringComparison.Ordinal))
                    throw new InvalidDataException("A benchmark requires the exact complete split GGUF set without duplicate parts.");
                paths = groups[0].Parts.Select(part => Path.Combine(directory, part.Path)).ToArray();
            }

            return new ModelBenchmarkInput(entry, paths.Select(Observe).ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException(ChangedMessage, ex);
        }

        static Snapshot Observe(string path)
        {
            var file = new FileInfo(path);
            if (!file.Exists || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                || file.Length <= 0)
                throw new InvalidDataException(ChangedMessage);
            return new Snapshot(path, file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
        }
    }

    internal Lease OpenLease(CancellationToken ct)
    {
        var streams = new List<FileStream>(_members.Length);
        try
        {
            RequireSamePaths();
            foreach (Snapshot member in _members)
            {
                ct.ThrowIfCancellationRequested();
                // Native llama-bench still opens the file by path. Retain the checked
                // read handle, denying ordinary concurrent write/delete on Windows.
                var read = new FileStream(member.Path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
                streams.Add(read);
                if (!member.Matches(read)) throw new InvalidDataException(ChangedMessage);
            }
            var lease = new Lease(this, streams);
            lease.RequireCurrent(ct);
            return lease;
        }
        catch (Exception ex)
        {
            foreach (FileStream stream in streams) stream.Dispose();
            if (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                throw new InvalidDataException(ChangedMessage, ex);
            throw;
        }
    }

    private void RequireSamePaths()
    {
        if (!_members.SequenceEqual(Capture(_entry)._members)) throw new InvalidDataException(ChangedMessage);
    }

    // Versioned file metadata only, not a digest of model bytes or physical device identity.
    internal static string? SingleFileObservation(long size, DateTime writeUtc, DateTime createdUtc) =>
        size > 0 && writeUtc.Kind == DateTimeKind.Utc && createdUtc.Kind == DateTimeKind.Utc
        && writeUtc > DateTime.UnixEpoch && createdUtc > DateTime.UnixEpoch
            ? FormattableString.Invariant($"file-meta-v1:{size}:{writeUtc.Ticks}:{createdUtc.Ticks}") : null;

    internal static string? ReadSingleFileObservation(FileInfo file)
    {
        if (GgufFileNaming.TryParseSplitPart(file.Name, out _) || !file.Exists
            || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline
                | FileAttributes.Device | (FileAttributes)0x00440000)) != 0)
            return null;
        return SingleFileObservation(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
    }

    internal sealed class Lease(ModelBenchmarkInput input, List<FileStream> streams) : IDisposable
    {
        internal string? CorroborateSingleFileObservation(CancellationToken ct)
        {
            RequireCurrent(ct);
            if (input._members is not [var member]
                || GgufFileNaming.TryParseSplitPart(member.Path, out _)) return null;
            return SingleFileObservation(member.Size, member.WriteUtc, member.CreatedUtc);
        }

        internal void RequireCurrent(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            input.RequireSamePaths();
            try
            {
                for (int i = 0; i < streams.Count; i++)
                    if (!input._members[i].Matches(streams[i])) throw new InvalidDataException(ChangedMessage);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new InvalidDataException(ChangedMessage, ex);
            }
            ct.ThrowIfCancellationRequested();
        }

        public void Dispose()
        {
            foreach (FileStream stream in streams) stream.Dispose();
        }
    }
}
