using System.Buffers.Binary;
using System.Text.Json;

namespace PaRuX.Server;

public sealed class TrainingExportVerification
{
    public string Kind { get; set; } = string.Empty;
    public bool Valid { get; set; }
    public List<string> Problems { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public int TensorCount { get; set; }
    public long ParameterCount { get; set; }
    public List<string> DataTypes { get; set; } = new();
    /// <summary>True when every floating-point tensor is F16 or BF16 (a 16-bit export).</summary>
    public bool SixteenBit { get; set; }
    public long TotalBytes { get; set; }
}

/// <summary>
/// Structural verification of a training export, without loading the model: safetensors files (header, dtypes,
/// shapes versus byte ranges), a merged model folder (config + weight headers and, when indexed, an exact
/// tensor name-to-shard mapping) and GGUF headers. No tensor payload content, model reload or evaluation is verified.
/// </summary>
public static class TrainingExportVerifier
{
    private const long MaxHeaderBytes = 100L * 1024 * 1024;
    private const long MaxIndexedHeaderBytes = 128L * 1024 * 1024;
    private const int MaxIndexBytes = 8 * 1024 * 1024;
    private const int MaxIndexedTensors = 200_000;
    private const int MaxIndexedShards = 512;
    private const int MaxTensorNameLength = 1024;
    private const FileAttributes NonOrdinary = FileAttributes.Directory | FileAttributes.ReparsePoint |
        FileAttributes.Offline | FileAttributes.Device | (FileAttributes)0x00440000; // Recall-on-open / recall-on-data-access.

    private static readonly Dictionary<string, int> DtypeBytes = new(StringComparer.Ordinal)
    {
        ["F64"] = 8, ["F32"] = 4, ["F16"] = 2, ["BF16"] = 2, ["I64"] = 8, ["I32"] = 4, ["I16"] = 2, ["I8"] = 1,
        ["U8"] = 1, ["BOOL"] = 1, ["U16"] = 2, ["U32"] = 4, ["U64"] = 8, ["F8_E4M3"] = 1, ["F8_E5M2"] = 1,
    };

    public static TrainingExportVerification VerifySafetensors(string path) => VerifySafetensors(path, null, null);

    private static TrainingExportVerification VerifySafetensors(string path, HashSet<string>? remainingIndexedNames,
        IndexedHeaderBudget? budget)
    {
        var result = new TrainingExportVerification { Kind = "safetensors" };
        try
        {
            // Do not prefetch tensor bytes while reading the length prefix or JSON header.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
            result.TotalBytes = stream.Length;
            if (stream.Length < 10) { result.Problems.Add("The file is too small to be a safetensors file."); return Finish(result); }
            Span<byte> lengthBytes = stackalloc byte[8];
            stream.ReadExactly(lengthBytes);
            ulong headerLength = BinaryPrimitives.ReadUInt64LittleEndian(lengthBytes);
            if (headerLength == 0 || headerLength > (ulong)MaxHeaderBytes || (long)headerLength + 8 > stream.Length)
            {
                result.Problems.Add("The safetensors header length is invalid.");
                return Finish(result);
            }
            if (budget is not null && !budget.TrySpend((long)headerLength))
            {
                result.Problems.Add("The indexed safetensors headers exceed the review byte limit.");
                return Finish(result);
            }
            byte[] header = new byte[(int)headerLength];
            stream.ReadExactly(header);
            using JsonDocument doc = JsonDocument.Parse(header, new JsonDocumentOptions
            {
                AllowDuplicateProperties = remainingIndexedNames is null
            });
            long dataLength = stream.Length - 8 - (long)headerLength;
            var ranges = new List<(long Begin, long End)>();
            var types = new SortedSet<string>(StringComparer.Ordinal);
            bool allSixteen = true, anyFloat = false, extraIndexedName = false;
            foreach (JsonProperty tensor in doc.RootElement.EnumerateObject())
            {
                if (tensor.Name == "__metadata__") continue;
                if (remainingIndexedNames is not null && !remainingIndexedNames.Remove(tensor.Name))
                    extraIndexedName = true;
                JsonElement t = tensor.Value;
                if (!t.TryGetProperty("dtype", out JsonElement dtypeElement) || dtypeElement.GetString() is not { } dtype
                    || !DtypeBytes.TryGetValue(dtype, out int size))
                { result.Problems.Add("Tensor '" + tensor.Name + "' has an unknown dtype."); continue; }
                if (!t.TryGetProperty("shape", out JsonElement shape) || shape.ValueKind != JsonValueKind.Array
                    || !t.TryGetProperty("data_offsets", out JsonElement offsets) || offsets.GetArrayLength() != 2)
                { result.Problems.Add("Tensor '" + tensor.Name + "' is missing shape or data_offsets."); continue; }
                long elements = 1;
                foreach (JsonElement dim in shape.EnumerateArray()) elements = checked(elements * dim.GetInt64());
                long begin = offsets[0].GetInt64(), end = offsets[1].GetInt64();
                if (begin < 0 || end < begin || end > dataLength)
                    result.Problems.Add("Tensor '" + tensor.Name + "' points outside the file (truncated download or write?).");
                else if (end - begin != elements * size)
                    result.Problems.Add("Tensor '" + tensor.Name + "' byte range does not match its shape and dtype.");
                ranges.Add((begin, end));
                types.Add(dtype);
                result.TensorCount++;
                result.ParameterCount += elements;
                if (dtype is "F32" or "F64" or "F16" or "BF16")
                {
                    anyFloat = true;
                    if (dtype is "F32" or "F64") allSixteen = false;
                }
            }
            if (extraIndexedName)
                result.Problems.Add("A tensor in this shard is not indexed to it.");
            if (remainingIndexedNames is { Count: > 0 })
                result.Problems.Add("The index names tensors not found in their declared shard.");
            if (result.TensorCount == 0) result.Problems.Add("The file contains no tensors.");
            ranges.Sort();
            for (int i = 1; i < ranges.Count; i++)
                if (ranges[i].Begin < ranges[i - 1].End) { result.Problems.Add("Tensor byte ranges overlap."); break; }
            if (ranges.Count > 0 && ranges[^1].End != dataLength)
                result.Warnings.Add("The data section has bytes that no tensor references.");
            result.DataTypes = types.ToList();
            result.SixteenBit = anyFloat && allSixteen;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or OverflowException or FormatException or ArgumentException)
        {
            result.Problems.Add("The file could not be read as safetensors: " + ex.GetType().Name + ".");
        }
        return Finish(result);
    }

    public static TrainingExportVerification VerifyModelFolder(string folder)
    {
        var result = new TrainingExportVerification { Kind = "model-folder" };
        if (!Directory.Exists(folder)) { result.Problems.Add("The folder does not exist."); return Finish(result); }
        if (!File.Exists(Path.Combine(folder, "config.json"))) result.Problems.Add("config.json is missing.");
        bool tokenizer = File.Exists(Path.Combine(folder, "tokenizer.json")) || File.Exists(Path.Combine(folder, "tokenizer.model"))
            || File.Exists(Path.Combine(folder, "tokenizer_config.json"));
        if (!tokenizer) result.Warnings.Add("No tokenizer files were found in the folder.");
        if (File.Exists(Path.Combine(folder, "adapter_config.json")) && !File.Exists(Path.Combine(folder, "config.json")))
            result.Problems.Add("This is a LoRA adapter folder, not a merged model. Merge it into the base model first.");

        var shards = new List<(string Path, HashSet<string>? IndexedNames)>();
        string index = Path.Combine(folder, "model.safetensors.index.json");
        try
        {
            if (TryObserveEntry(index, out FileAttributes attributes))
            {
                if ((attributes & NonOrdinary) != 0)
                    throw new InvalidDataException("The shard index is not an ordinary file.");
                foreach (var group in ReadShardIndex(index))
                {
                    string full = Path.Combine(folder, group.File);
                    if (!TryObserveEntry(full, out FileAttributes shardAttributes) || (shardAttributes & NonOrdinary) != 0)
                        result.Problems.Add("Shard listed in the index is missing or not an ordinary file: " + group.File);
                    else
                        shards.Add((full, group.TensorNames));
                }
            }
            else
                shards.AddRange(Directory.EnumerateFiles(folder, "*.safetensors").Select(path => (path, (HashSet<string>?)null)));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            result.Problems.Add("The safetensors shard index or inventory could not be verified.");
            return Finish(result);
        }
        if (shards.Count == 0) result.Problems.Add("No safetensors weight files were found.");

        bool allSixteen = shards.Count > 0;
        var types = new SortedSet<string>(StringComparer.Ordinal);
        var indexedBudget = new IndexedHeaderBudget();
        foreach (var (shard, indexedNames) in shards)
        {
            TrainingExportVerification one = VerifySafetensors(shard, indexedNames, indexedNames is null ? null : indexedBudget);
            result.TensorCount += one.TensorCount;
            result.ParameterCount += one.ParameterCount;
            result.TotalBytes += one.TotalBytes;
            foreach (string type in one.DataTypes) types.Add(type);
            allSixteen &= one.SixteenBit;
            foreach (string problem in one.Problems) result.Problems.Add(Path.GetFileName(shard) + ": " + problem);
        }
        result.DataTypes = types.ToList();
        result.SixteenBit = allSixteen;
        return Finish(result);
    }

    private sealed record IndexedShard(string File, HashSet<string> TensorNames);

    private sealed class IndexedHeaderBudget
    {
        private long _remaining = MaxIndexedHeaderBytes;

        internal bool TrySpend(long bytes)
        {
            if (bytes > _remaining)
            {
                _remaining = 0;
                return false;
            }
            _remaining -= bytes;
            return true;
        }
    }

    private static IReadOnlyCollection<IndexedShard> ReadShardIndex(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long size = stream.Length;
        if (size is < 2 or > MaxIndexBytes) throw new InvalidDataException("Unsupported shard index size.");
        byte[] bytes = new byte[(int)size];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("The shard index changed during review.");
        ReadOnlyMemory<byte> json = bytes.AsMemory(bytes.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0);
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 16 });
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("weight_map", out JsonElement map) || map.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The shard index has no valid weight map.");

        var shards = new Dictionary<string, IndexedShard>(StringComparer.OrdinalIgnoreCase);
        int count = 0;
        foreach (JsonProperty tensor in map.EnumerateObject())
        {
            if (++count > MaxIndexedTensors || tensor.Name is "__metadata__" || tensor.Name.Length is < 1 or > MaxTensorNameLength ||
                tensor.Value.ValueKind != JsonValueKind.String || tensor.Value.GetString() is not { } file ||
                !file.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) || file.Contains("..", StringComparison.Ordinal) ||
                !ModelDownloadProvenanceManifestStore.IsSafeFileName(file))
                throw new InvalidDataException("The shard index contains an unsupported tensor or shard name.");
            if (!shards.TryGetValue(file, out IndexedShard? group))
            {
                if (shards.Count >= MaxIndexedShards) throw new InvalidDataException("Too many indexed shards.");
                shards.Add(file, group = new IndexedShard(file, new(StringComparer.Ordinal)));
            }
            if (file != group.File || !group.TensorNames.Add(tensor.Name))
                throw new InvalidDataException("The shard index contains ambiguous records.");
        }
        if (count == 0) throw new InvalidDataException("The shard index does not name any tensors.");
        return shards.Values;
    }

    private static bool TryObserveEntry(string path, out FileAttributes attributes)
    {
        try { attributes = File.GetAttributes(path); return true; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            attributes = default;
            return false;
        }
    }

    public static TrainingExportVerification VerifyGguf(string path)
    {
        var result = new TrainingExportVerification { Kind = "gguf" };
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            result.TotalBytes = stream.Length;
            Span<byte> head = stackalloc byte[24];
            if (stream.Length < 24 || stream.Read(head) != 24) { result.Problems.Add("The file is too small to be a GGUF."); return Finish(result); }
            if (head[0] != 'G' || head[1] != 'G' || head[2] != 'U' || head[3] != 'F') { result.Problems.Add("Missing GGUF magic."); return Finish(result); }
            uint version = BitConverter.ToUInt32(head[4..8]);
            ulong tensors = BitConverter.ToUInt64(head[8..16]);
            ulong metadata = BitConverter.ToUInt64(head[16..24]);
            if (version is < 2 or > 3) result.Problems.Add("Unsupported GGUF version " + version + ".");
            if (tensors == 0 || tensors > 1_000_000) result.Problems.Add("The GGUF tensor count is implausible.");
            if (metadata == 0 || metadata > 1_000_000) result.Problems.Add("The GGUF metadata count is implausible.");
            result.TensorCount = (int)Math.Min(tensors, int.MaxValue);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { result.Problems.Add("The file could not be read."); }
        return Finish(result);
    }

    public static TrainingExportVerification Verify(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            return Finish(new TrainingExportVerification { Kind = "unknown", Problems = { "Give an absolute local path." } });
        if (Directory.Exists(path)) return VerifyModelFolder(path);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (!File.Exists(path)) return Finish(new TrainingExportVerification { Kind = "unknown", Problems = { "The path does not exist." } });
        return ext switch
        {
            ".safetensors" => VerifySafetensors(path),
            ".gguf" => VerifyGguf(path),
            _ => Finish(new TrainingExportVerification { Kind = "unknown", Problems = { "Only .safetensors, .gguf or a model folder can be verified." } })
        };
    }

    private static TrainingExportVerification Finish(TrainingExportVerification result)
    {
        result.Valid = result.Problems.Count == 0;
        return result;
    }
}
