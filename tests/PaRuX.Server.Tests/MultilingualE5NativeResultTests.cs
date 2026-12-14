using System.Buffers.Binary;
using System.Text.Json;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MultilingualE5NativeResultTests : IDisposable
{
    // Authored ConstantOfShape graph from EmbeddingPackNativeFixtureTests, not model weights.
    // The single float32 constant is expanded to [1,8,384] by actual ONNX Runtime.
    private const string Model =
        "CAgSF1BhUnVYIHN5bnRoZXRpYyBmaXh0dXJlOpgCCkYKBXNoYXBlEhFsYXN0X2hpZGRlbl9zdGF0ZSIPQ29uc3RhbnRPZlNoYXBlKhkKBXZhbHVlKg0KAQEQAUIASgQAAIA/oAEEEgllbWJlZGRpbmcqJgoBAxAHQgVzaGFwZUoYAQAAAAAAAAAIAAAAAAAAAIABAAAAAAAAWiEKCWlucHV0X2lkcxIUChIIBxIOCgIIAQoIEgZ0b2tlbnNaJgoOYXR0ZW50aW9uX21hc2sSFAoSCAcSDgoCCAEKCBIGdG9rZW5zWiYKDnRva2VuX3R5cGVfaWRzEhQKEggHEg4KAggBCggSBnRva2Vuc2IoChFsYXN0X2hpZGRlbl9zdGF0ZRITChEIARINCgIIAQoCCAgKAwiAA0ICEA0=";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-native-e5-result-");

    [Theory]
    [InlineData(0.0f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void No_usable_vector_keeps_the_native_probe_dimension_unknown(float value)
    {
        using var provider = Open(value);
        using var status = JsonSerializer.SerializeToDocument(provider.GetStatus(probe: true));
        Assert.True(status.RootElement.GetProperty("installed").GetBoolean());
        Assert.True(status.RootElement.GetProperty("loaded").GetBoolean());
        Assert.Equal(JsonValueKind.Null, status.RootElement.GetProperty("probeDimensions").ValueKind);
        Assert.Null(provider.TryEmbed("paper"));
        Assert.Null(Assert.Single(provider.TryEmbedBatch(["paper"])));
    }

    [Theory]
    [InlineData(1.0f)]
    [InlineData(-1.0f)]
    [InlineData(float.Epsilon)]
    [InlineData(-float.Epsilon)]
    [InlineData(float.MaxValue)]
    [InlineData(-float.MaxValue)]
    public void Finite_nonzero_vectors_are_normalized_without_overflow_or_underflow(float value)
    {
        using var provider = Open(value);
        using var status = JsonSerializer.SerializeToDocument(provider.GetStatus(probe: true));
        Assert.Equal(MultilingualE5EmbeddingProvider.Dimensions,
            status.RootElement.GetProperty("probeDimensions").GetInt32());
        Check(provider.TryEmbed("paper"));
        Check(Assert.Single(provider.TryEmbedBatch(["paper"])));

        void Check(float[]? output)
        {
            Assert.NotNull(output);
            Assert.Equal(MultilingualE5EmbeddingProvider.Dimensions, output.Length);
            float expected = MathF.Sign(value) / MathF.Sqrt(output.Length);
            Assert.All(output, coefficient => Assert.Equal(expected, coefficient, 6));
        }
    }

    private MultilingualE5EmbeddingProvider Open(float value)
    {
        byte[] bytes = Convert.FromBase64String(Model);
        int coefficient = Assert.Single(Enumerable.Range(0, bytes.Length - 3),
            i => BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i, 4)) == 1);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(coefficient, 4), value);
        File.WriteAllBytes(Path.Combine(_root.FullName, "model.onnx"), bytes);
        string[] pieces = ["<s>", "<pad>", "</s>", "<unk>", "▁query:", "▁passage:", "▁probe", "▁paper"];
        var vocab = Enumerable.Range(0, 1000)
            .Select(i => new object[] { i < pieces.Length ? pieces[i] : "fixture" + i, -1.0 }).ToArray();
        File.WriteAllText(Path.Combine(_root.FullName, "tokenizer.json"),
            JsonSerializer.Serialize(new { model = new { type = "Unigram", unk_id = 3, vocab } }));
        return new MultilingualE5EmbeddingProvider(_root.FullName);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
