using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// Read-only exact group partitioning for one finite UTF-8 JSONL snapshot. A later owner-only
/// writer must consume the reviewed plan, not independently reopen or reassign the rows.
/// </summary>
internal static class GroupedDatasetSplitPlanner
{
    internal const string AlgorithmVersion = "whole-group-deficit-sha256-v1";
    internal const int MaximumSourceBytes = LocalExactDatasetRead.MaximumSnapshotBytes;
    internal const int MaximumLineBytes = 256 * 1024;
    internal const int MaximumRows = 20_000;
    private const int KeyCharacters = 256;
    private const int TotalBasisPoints = 10_000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal sealed record Partition(GroupedDatasetSplitPartition Evidence, IReadOnlyList<ReadOnlyMemory<byte>> Lines);
    internal sealed record Plan(GroupedDatasetSplitPreview Preview, Partition Train, Partition Validation, Partition Test)
    {
        internal bool MatchesReviewedSha256(string? expected) => expected is { Length: 64 }
            && string.Equals(Preview.PreviewSha256, expected, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class Group(string key)
    {
        internal string Key { get; } = key;
        internal int RowCount { get; set; }
        internal string Tie { get; set; } = string.Empty;
        internal int Bucket { get; set; } = -1;
    }

    private sealed record Row(ReadOnlyMemory<byte> Bytes, Group Group);

    internal static Plan Prepare(ReadOnlySpan<byte> admittedSource, GroupedDatasetSplitRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        // Freeze the complete caller-owned snapshot and exact options before deriving any evidence.
        string column = request.GroupColumn, sourcePath = request.SourcePath;
        int train = request.TrainBasisPoints, validation = request.ValidationBasisPoints, seed = request.Seed;
        ValidateOptions(column, train, validation);
        if (admittedSource.Length is < 1 or > MaximumSourceBytes)
            throw new InvalidDataException("Grouped splits require a complete UTF-8 JSONL source no larger than 32 MiB.");

        byte[] source = admittedSource.ToArray();
        try { _ = StrictUtf8.GetCharCount(source); }
        catch (DecoderFallbackException) { throw new InvalidDataException("The grouped split source is not valid UTF-8."); }
        ct.ThrowIfCancellationRequested();

        var groups = new Dictionary<string, Group>(StringComparer.Ordinal);
        var rows = new List<Row>();
        int offset = 0;
        while (offset < source.Length)
        {
            ct.ThrowIfCancellationRequested();
            int remaining = source.Length - offset;
            int scan = Math.Min(remaining, MaximumLineBytes + 2); // At most one CR plus the LF delimiter.
            int lf = source.AsSpan(offset, scan).IndexOf((byte)'\n');
            int length = lf >= 0 ? lf : remaining;
            if (lf > 0 && source[offset + lf - 1] == (byte)'\r') length--;
            if (length is < 1 or > MaximumLineBytes || rows.Count >= MaximumRows)
                throw new InvalidDataException("Grouped splits require complete nonempty JSONL records within the line and row limits.");
            ReadOnlyMemory<byte> line = source.AsMemory(offset, length);
            // CR is only admitted as half of a CRLF line delimiter, not as part of a record.
            if (line.Span.IndexOf((byte)'\r') >= 0)
                throw new InvalidDataException("Only LF or CRLF JSONL record delimiters are supported.");
            int number = rows.Count + 1;
            string key = ReadGroupKey(line, column, number, ct);
            if (!groups.TryGetValue(key, out Group? group))
            {
                group = new Group(key);
                group.Tie = SeededTie(seed, key);
                groups.Add(key, group);
            }
            group.RowCount++;
            rows.Add(new(line, group));
            offset += lf >= 0 ? lf + 1 : remaining;
        }

        int[] target = [train, validation, TotalBasisPoints - train - validation];
        int[] assignedRows = new int[3], assignedGroups = new int[3];
        int[] active = Enumerable.Range(0, 3).Where(i => target[i] > 0).ToArray();
        if (groups.Count < active.Length)
            throw new InvalidDataException("There are too few distinct groups for the requested nonempty partitions.");

        // Largest indivisible groups first. Seed only determines stable tie-breaking.
        var ordered = groups.Values.OrderByDescending(g => g.RowCount)
            .ThenBy(g => g.Tie, StringComparer.Ordinal).ThenBy(g => g.Key, StringComparer.Ordinal).ToArray();
        for (int index = 0; index < ordered.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            Group group = ordered[index];
            int empty = active.Count(i => assignedGroups[i] == 0);
            bool reserve = ordered.Length - index == empty;
            int chosen = active.Where(i => !reserve || assignedGroups[i] == 0)
                .OrderByDescending(i => (long)target[i] * rows.Count - (long)assignedRows[i] * TotalBasisPoints)
                .ThenBy(i => i).First();
            group.Bucket = chosen;
            assignedRows[chosen] += group.RowCount;
            assignedGroups[chosen]++;
        }

        // Preserve source-relative order within each output. Normalize record endings to LF,
        // but do not flatten, redact, synthesize or deduplicate source records.
        List<ReadOnlyMemory<byte>>[] lines = [new(), new(), new()];
        foreach (Row row in rows)
        {
            ct.ThrowIfCancellationRequested();
            lines[row.Group.Bucket].Add(row.Bytes);
        }
        Partition a = BuildPartition(lines[0], assignedGroups[0], ct);
        Partition b = BuildPartition(lines[1], assignedGroups[1], ct);
        Partition c = BuildPartition(lines[2], assignedGroups[2], ct);
        string sourceSha = Hex(SHA256.HashData(source));
        ct.ThrowIfCancellationRequested();
        string previewSha = Hex(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            AlgorithmVersion, SourcePath = sourcePath, SourceSha256 = sourceSha, GroupColumn = column, Seed = seed,
            TrainBasisPoints = train, ValidationBasisPoints = validation,
            SourceRows = rows.Count, TotalGroups = groups.Count,
            Train = a.Evidence, Validation = b.Evidence, Test = c.Evidence
        })));
        return new(new()
        {
            Algorithm = AlgorithmVersion, SourceSha256 = sourceSha, PreviewSha256 = previewSha,
            SourceRows = rows.Count, TotalGroups = groups.Count,
            Train = a.Evidence, Validation = b.Evidence, Test = c.Evidence
        }, a, b, c);
    }

    internal static void ValidateOptions(string? column, int train, int validation)
    {
        if (!IsKey(column))
            throw new InvalidDataException("Choose an exact, nonempty group column without surrounding whitespace or control characters.");
        if (train is <= 0 or >= TotalBasisPoints || validation < 0 || validation >= TotalBasisPoints - train)
            throw new InvalidDataException("Train must be positive; train and validation must leave a positive test share.");
    }

    private static string ReadGroupKey(ReadOnlyMemory<byte> line, string column, int row, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 32 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"Grouped split record {row} is not a JSON object.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            string? selected = null;
            foreach (JsonProperty property in doc.RootElement.EnumerateObject())
            {
                ct.ThrowIfCancellationRequested();
                if (!names.Add(property.Name))
                    throw new InvalidDataException($"Grouped split record {row} has a duplicate column.");
                if (string.Equals(property.Name, column, StringComparison.Ordinal) && property.Value.ValueKind == JsonValueKind.String)
                    selected = property.Value.GetString();
            }
            if (!IsKey(selected))
                throw new InvalidDataException($"Grouped split record {row} does not contain an exact, valid string group key.");
            return selected!;
        }
        // Do not expose parser fragments, column names or any raw data in diagnostics.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException($"Grouped split record {row} contains invalid JSON.");
        }
    }

    private static bool IsKey(string? value)
    {
        if (value is null || value.Length is < 1 or > KeyCharacters
            || char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]) || value.Any(char.IsControl))
            return false;
        try { _ = StrictUtf8.GetByteCount(value); return true; }
        catch (EncoderFallbackException) { return false; }
    }

    private static string SeededTie(int seed, string key)
    {
        Span<byte> prefix = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, seed);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(prefix);
        hash.AppendData(StrictUtf8.GetBytes(key));
        return Hex(hash.GetHashAndReset());
    }

    private static Partition BuildPartition(List<ReadOnlyMemory<byte>> lines, int groupCount, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long bytes = 0;
        foreach (ReadOnlyMemory<byte> line in lines)
        {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(line.Span);
            hash.AppendData("\n"u8);
            bytes += line.Length + 1L;
        }
        return new(new() { Rows = lines.Count, Groups = groupCount, Bytes = bytes, Sha256 = Hex(hash.GetHashAndReset()) },
            lines.AsReadOnly());
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
