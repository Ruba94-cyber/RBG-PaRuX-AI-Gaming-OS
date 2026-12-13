using System.Buffers.Binary;
using System.Text;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TrainingShardedExportIndexTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "parux-indexed-export-fixture-" + Guid.NewGuid().ToString("N"));
    private const string Index = "model.safetensors.index.json";
    private const string First = "model-00001-of-00002.safetensors";
    private const string Second = "model-00002-of-00002.safetensors";
    private const string Tensor = """{"dtype":"F16","shape":[2],"data_offsets":[0,4]}""";
    private const string SecondTensor = """{"dtype":"F16","shape":[2],"data_offsets":[4,8]}""";

    public TrainingShardedExportIndexTests()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "config.json"), "{}");
        File.WriteAllText(Path.Combine(_folder, "tokenizer.json"), "{}");
    }

    [Fact]
    public void Exact_independent_shards_pass_in_any_index_order_with_metadata_excluded()
    {
        Shard(First, $$"""{"__metadata__":{"format":"pt"},"encoder.weight":{{Tensor}}}""");
        Shard(Second, $$"""{"decoder.weight":{{Tensor}}}""");
        WriteIndex($$"""
            {"metadata":{"total_size":8},"weight_map":{"decoder.weight":"{{Second}}","encoder.weight":"{{First}}" } }
            """, withBom: true);
        var result = TrainingExportVerifier.VerifyModelFolder(_folder);
        Assert.True(result.Valid, string.Join("; ", result.Problems));
        Assert.Equal(2, result.TensorCount);
        Assert.Equal(4, result.ParameterCount);
        Assert.True(result.SixteenBit);
        Assert.Empty(result.Problems);
    }

    [Theory]
    [InlineData("swapped")]
    [InlineData("missing")]
    [InlineData("case-drift")]
    [InlineData("extra")]
    [InlineData("repeated-across-shards")]
    public void Does_not_credit_structurally_valid_shards_with_an_inexact_inventory(string mismatch)
    {
        Shard(First, mismatch == "extra"
            ? $$"""{"encoder.weight":{{Tensor}},"unexpected.weight":{{SecondTensor}}}"""
            : $$"""{"encoder.weight":{{Tensor}}}""", mismatch == "extra" ? 8 : 4);
        Shard(Second, mismatch == "repeated-across-shards"
            ? $$"""{"encoder.weight":{{Tensor}}}"""
            : $$"""{"decoder.weight":{{Tensor}}}""");
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [mismatch == "case-drift" ? "Encoder.weight" : "encoder.weight"] = mismatch == "swapped" ? Second : First,
            [mismatch == "missing" ? "missing.weight" : "decoder.weight"] = mismatch == "swapped" ? First : Second
        };
        WriteIndex(System.Text.Json.JsonSerializer.Serialize(new { weight_map = mapping }));
        var result = TrainingExportVerifier.VerifyModelFolder(_folder);
        Assert.False(result.Valid);
        Assert.Contains(result.Problems, p => p.Contains("not indexed to it", StringComparison.Ordinal) ||
            p.Contains("not found in their declared shard", StringComparison.Ordinal));
    }

    [Fact]
    public void Duplicate_manifest_entry_never_gets_structural_credit()
    {
        Shard(First, $$"""{"encoder.weight":{{Tensor}}}""");
        Shard(Second, $$"""{"decoder.weight":{{Tensor}}}""");
        WriteIndex($$"""
            {"weight_map":{"encoder.weight":"{{Second}}","encoder.weight":"{{First}}","decoder.weight":"{{Second}}" } }
            """);
        var result = TrainingExportVerifier.VerifyModelFolder(_folder);
        Assert.False(result.Valid);
        Assert.Equal(0, result.TensorCount);
    }

    [Fact]
    public void Duplicate_shard_header_name_does_not_count_twice()
    {
        Shard(First, $$"""{"encoder.weight":{{Tensor}},"encoder.weight":{{SecondTensor}}}""", 8);
        WriteIndex($$"""{"weight_map":{"encoder.weight":"{{First}}" } }""");
        Assert.False(TrainingExportVerifier.VerifyModelFolder(_folder).Valid);
    }

    [Fact]
    public void Existing_non_file_index_does_not_fall_back_to_legacy_scanning()
    {
        Shard(First, $$"""{"encoder.weight":{{Tensor}}}""");
        Directory.CreateDirectory(Path.Combine(_folder, Index));
        var result = TrainingExportVerifier.VerifyModelFolder(_folder);
        Assert.False(result.Valid);
        Assert.Equal(0, result.TensorCount);
    }

    [Fact]
    public void Zero_or_oversized_indexes_do_not_certify_an_export()
    {
        Shard(First, $$"""{"encoder.weight":{{Tensor}}}""");
        WriteIndex("""{"weight_map":{}}""");
        Assert.False(TrainingExportVerifier.VerifyModelFolder(_folder).Valid);
        using (var stream = File.Open(Path.Combine(_folder, Index), FileMode.Create))
            stream.SetLength(8 * 1024 * 1024 + 1);
        Assert.False(TrainingExportVerifier.VerifyModelFolder(_folder).Valid);
    }

    [Fact]
    public void Unindexed_folder_retains_existing_structural_diagnostics()
    {
        Shard("model.safetensors", $$"""{"encoder.weight":{{Tensor}}}""");
        var result = TrainingExportVerifier.VerifyModelFolder(_folder);
        Assert.True(result.Valid);
        Assert.Equal(1, result.TensorCount);
    }

    private void Shard(string name, string json, int dataLength = 4)
    {
        byte[] header = Encoding.UTF8.GetBytes(json);
        byte[] bytes = new byte[8 + header.Length + dataLength];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, (ulong)header.Length);
        header.CopyTo(bytes, 8);
        File.WriteAllBytes(Path.Combine(_folder, name), bytes);
    }

    private void WriteIndex(string json, bool withBom = false) =>
        File.WriteAllText(Path.Combine(_folder, Index), json, new UTF8Encoding(withBom));

    public void Dispose() => Directory.Delete(_folder, true);
}
