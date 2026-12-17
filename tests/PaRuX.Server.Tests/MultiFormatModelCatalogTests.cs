using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MultiFormatModelCatalogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-multiformat-models-" + Guid.NewGuid().ToString("N"));

    public MultiFormatModelCatalogTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Exl3_and_onnx_variants_can_coexist_for_same_logical_model()
    {
        MultiFormatModelCatalog catalog = Catalog();
        string exl3 = Path.Combine(catalog.GetManagedVariantRoot(ManagedModelFormat.Exl3), "qwen", "rev-a", "4bpw");
        Directory.CreateDirectory(exl3);
        File.WriteAllText(Path.Combine(exl3, "config.json"), "{}");
        File.WriteAllBytes(Path.Combine(exl3, "model.safetensors"), new byte[] { 1, 2, 3 });
        string onnx = Path.Combine(catalog.GetManagedVariantRoot(ManagedModelFormat.Onnx), "qwen", "rev-a", "fp16");
        Directory.CreateDirectory(onnx);
        File.WriteAllBytes(Path.Combine(onnx, "model.onnx"), new byte[] { 4, 5, 6 });
        File.WriteAllText(Path.Combine(onnx, "genai_config.json"), "{}");
        File.WriteAllText(Path.Combine(onnx, "chat_template.jinja"), "{{ messages }}");

        ManagedModelCatalogEntry exl3Entry = catalog.Register(new ManagedModelVariantIdentity(
            "Qwen/Qwen3", "rev-a", "exl3-4bpw", ManagedModelFormat.Exl3, "4.0bpw", exl3));
        ManagedModelCatalogEntry onnxEntry = catalog.Register(new ManagedModelVariantIdentity(
            "Qwen/Qwen3", "rev-a", "onnx-fp16", ManagedModelFormat.Onnx, "fp16", onnx));

        IReadOnlyList<ManagedModelCatalogEntry> entries = catalog.List(
            Array.Empty<ManagedModelInfo>(), new LocalInferenceEngineRegistry());

        Assert.Equal(2, entries.Count);
        Assert.NotEqual(exl3Entry.Variant.StableKey, onnxEntry.Variant.StableKey);
        Assert.Contains(LocalInferenceEngineRegistry.ExLlamaV3Id,
            entries.Single(entry => entry.Variant.Format == ManagedModelFormat.Exl3).CompatibleEngineIds);
        Assert.Contains(LocalInferenceEngineRegistry.WindowsMlGenAiId,
            entries.Single(entry => entry.Variant.Format == ManagedModelFormat.Onnx).CompatibleEngineIds);
        Assert.DoesNotContain(LocalInferenceEngineRegistry.TensorRtRtxWindowsMlId,
            entries.Single(entry => entry.Variant.Format == ManagedModelFormat.Onnx).CompatibleEngineIds);
    }

    [Fact]
    public void Legacy_gguf_is_projected_without_rewriting_old_library()
    {
        MultiFormatModelCatalog catalog = Catalog();
        string path = Path.Combine(_root, "legacy-Q4_K_M.gguf");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4 });
        var legacy = new ManagedModelInfo
        {
            FileName = Path.GetFileName(path),
            FilePath = path,
            SizeBytes = 4,
            LastWriteTimeUtc = File.GetLastWriteTimeUtc(path),
            Quantization = "Q4_K_M",
            RepoId = "owner/model"
        };

        ManagedModelCatalogEntry entry = Assert.Single(catalog.List(
            new[] { legacy }, new LocalInferenceEngineRegistry()));

        Assert.Equal(ManagedModelFormat.Gguf, entry.Variant.Format);
        Assert.Equal("owner/model", entry.Variant.LogicalModelId);
        Assert.Equal(path, entry.Variant.ArtifactPath);
        Assert.True(File.Exists(path));
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("file-grew", false)]
    [InlineData("file-stamp", false)]
    [InlineData("stale-inventory", false)]
    [InlineData("bad-cache-digest", false)]
    [InlineData("reparse", false)]
    public void Legacy_projection_only_reuses_digest_and_revision_for_matching_metadata(string change, bool reusable)
    {
        const string repo = "fixture/model";
        const string name = "fixture.gguf";
        string path = Path.Combine(_root, name);
        string statePath = Path.Combine(_root, ".revisions.json");
        var revisions = new ManagedModelRevisionStore(statePath);
        var catalog = new MultiFormatModelCatalog(_root, revisions: revisions, hasNvidiaCudaAdapter: () => false);
        byte[] fixture = [1, 2, 3, 4];
        if (change == "reparse")
        {
            if (!OperatingSystem.IsLinux()) return; // Portable symlink fixture; Windows reparse validation is separate.
            string target = Path.Combine(_root, "fixture.bin");
            File.WriteAllBytes(target, fixture);
            File.CreateSymbolicLink(path, target);
        }
        else File.WriteAllBytes(path, fixture);
        var before = new FileInfo(path);
        DateTime stamp = before.LastWriteTimeUtc;
        string digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(fixture));
        string publishedRevision = new('a', 40);
        revisions.Save(new ManagedModelRevisionRecord
        {
            RepoId = repo, FileName = name, RepoRevision = publishedRevision,
            LocalSha256 = digest, SizeBytes = before.Length, LastWriteTimeUtc = stamp
        });
        if (change == "file-grew")
        {
            File.WriteAllBytes(path, [1, 2, 3, 4, 5]);
            File.SetLastWriteTimeUtc(path, stamp);
        }
        if (change == "file-stamp") File.SetLastWriteTimeUtc(path, stamp.AddMinutes(-10));
        if (change == "bad-cache-digest") File.WriteAllText(statePath, File.ReadAllText(statePath).Replace(digest, "unverified"));
        var observed = new FileInfo(path);
        var inventory = new ManagedModelInfo
        {
            RepoId = repo, FileName = name, FilePath = path,
            SizeBytes = observed.Length, LastWriteTimeUtc = change == "stale-inventory" ? stamp.AddMinutes(-1) : observed.LastWriteTimeUtc
        };
        byte[] cache = File.ReadAllBytes(statePath);

        ManagedModelCatalogEntry entry = Assert.Single(catalog.List([inventory], new LocalInferenceEngineRegistry()));

        Assert.Equal(reusable ? publishedRevision : "local", entry.Variant.Revision);
        Assert.Equal(reusable ? digest : null, entry.Variant.Sha256);
        Assert.Equal(ManagedModelFormat.Gguf, entry.Variant.Format);
        Assert.Equal(cache, File.ReadAllBytes(statePath));
    }

    [Theory]
    [InlineData("config")]
    [InlineData("weights")]
    [InlineData("nested-weights")]
    [InlineData("directory")]
    public void Registered_exl3_loses_its_serving_engine_until_the_same_layout_is_restored(string change)
    {
        MultiFormatModelCatalog catalog = Catalog();
        var engines = new LocalInferenceEngineRegistry();
        string model = Path.Combine(catalog.GetManagedVariantRoot(ManagedModelFormat.Exl3), "fixture");
        string config = Path.Combine(model, "config.json");
        string weights = Path.Combine(model, "weights.safetensors");
        string nested = Path.Combine(model, "nested", "weights.safetensors");
        Directory.CreateDirectory(model);
        File.WriteAllText(config, "{}");
        File.WriteAllBytes(weights, [1, 2, 3]);
        var registered = catalog.Register(new("fixture/model", "fixture-a", "4bpw", ManagedModelFormat.Exl3, "4bpw", model));
        string manifest = Path.Combine(_root, ".catalog.json");
        byte[] saved = File.ReadAllBytes(manifest);
        Assert.Contains(LocalInferenceEngineRegistry.ExLlamaV3Id, Assert.Single(catalog.List([], engines)).CompatibleEngineIds);

        switch (change)
        {
            case "config": File.Delete(config); break;
            case "weights": File.Delete(weights); break;
            case "nested-weights":
                Directory.CreateDirectory(Path.GetDirectoryName(nested)!);
                File.Move(weights, nested);
                break;
            case "directory": Directory.Move(model, model + "-gone"); break;
        }

        var incomplete = Assert.Single(catalog.List([], engines));
        Assert.False(incomplete.StructureValidated);
        Assert.Empty(incomplete.CompatibleEngineIds);
        Assert.Equal(registered.Variant, incomplete.Variant);
        Assert.Equal(saved, File.ReadAllBytes(manifest));

        if (change == "directory") Directory.Move(model + "-gone", model);
        else if (change == "config") File.WriteAllText(config, "{}");
        else if (change == "nested-weights") File.Move(nested, weights);
        else File.WriteAllBytes(weights, [1, 2, 3]);

        var restored = Assert.Single(catalog.List([], engines));
        Assert.True(restored.StructureValidated);
        Assert.Contains(LocalInferenceEngineRegistry.ExLlamaV3Id, restored.CompatibleEngineIds);
        Assert.Equal(saved, File.ReadAllBytes(manifest));
    }

    [Fact]
    public void An_exl3_registration_outside_the_managed_library_is_not_admitted_by_the_projection()
    {
        string managed = Path.Combine(_root, "managed");
        string outside = Path.Combine(_root, "outside");
        string manifest = Path.Combine(managed, ".catalog.json");
        int adapterReads = 0;
        var catalog = new MultiFormatModelCatalog(managed, manifest,
            new ManagedModelRevisionStore(Path.Combine(managed, ".revisions.json")),
            hasNvidiaCudaAdapter: () => { adapterReads++; return true; });
        string model = Path.Combine(managed, "fixture");
        Directory.CreateDirectory(model);
        File.WriteAllText(Path.Combine(model, "config.json"), "{}");
        File.WriteAllBytes(Path.Combine(model, "weights.safetensors"), [1, 2, 3]);
        catalog.Register(new("fixture/model", "fixture-a", "4bpw", ManagedModelFormat.Exl3, "4bpw", model));
        Directory.Move(model, outside);
        var wire = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifest))!;
        wire[0]!["variant"]!["artifactPath"] = outside;
        File.WriteAllText(manifest, wire.ToJsonString());

        var entry = Assert.Single(catalog.List([], new LocalInferenceEngineRegistry()));
        Assert.False(entry.StructureValidated);
        Assert.Empty(entry.CompatibleEngineIds);
        Assert.Equal(0, adapterReads);
    }

    [Fact]
    public void Invalid_exl3_structure_is_rejected()
    {
        MultiFormatModelCatalog catalog = Catalog();
        string exl3 = Path.Combine(catalog.GetManagedVariantRoot(ManagedModelFormat.Exl3), "broken");
        Directory.CreateDirectory(exl3);
        File.WriteAllText(Path.Combine(exl3, "config.json"), "{}");

        InvalidDataException error = Assert.Throws<InvalidDataException>(() => catalog.Register(
            new ManagedModelVariantIdentity(
                "owner/model", "rev", "broken", ManagedModelFormat.Exl3, "4bpw", exl3)));

        Assert.Contains("safetensors", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Managed_registration_cannot_escape_library_root()
    {
        MultiFormatModelCatalog catalog = Catalog();
        string outside = Path.Combine(Path.GetTempPath(), "outside-" + Guid.NewGuid().ToString("N") + ".onnx");
        File.WriteAllBytes(outside, new byte[] { 1 });
        try
        {
            Assert.Throws<InvalidDataException>(() => catalog.Register(new ManagedModelVariantIdentity(
                "owner/model", "rev", "onnx", ManagedModelFormat.Onnx, "fp16", outside)));
        }
        finally { try { File.Delete(outside); } catch { } }
    }

    // These tests are about catalog coexistence, not hardware. The adapter is made explicit here so the EXL3
    // assertions do not depend on the host GPU; the NVIDIA requirement has its own tests.
    private MultiFormatModelCatalog Catalog() => new(
        _root,
        Path.Combine(_root, ".catalog.json"),
        new ManagedModelRevisionStore(Path.Combine(_root, ".revisions.json")),
        hasNvidiaCudaAdapter: () => true);
}
