using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BundledBaselineRuntimeBootstrapTests
{
    [Theory]
    [InlineData("Cuda13", "Vulkan,Cuda13")]
    [InlineData("Vulkan", "Vulkan")]
    [InlineData("None", "Vulkan")]
    public void Vulkan_baseline_is_always_installed_and_cuda13_is_added_only_for_supported_hardware(string target, string expected)
    {
        // Real clean install on an RTX 5080: only CUDA 13.4 was installed, and the media assistant (which runs on the
        // bundled Vulkan runtime) failed with "File not found ...llama.cpp-b10549-vulkan\llama-server.exe".
        var kind = System.Enum.Parse<BundledBaselineRuntimeKind>(target);

        Assert.Equal(expected, string.Join(",", BundledBaselineRuntimeBootstrap.BaselinesToInstall(kind)));
    }

    [Fact]
    public void Bootstrap_is_not_a_module_initializer_because_its_hardware_probe_deadlocks_there()
    {
        System.Reflection.MethodInfo initialize = typeof(BundledBaselineRuntimeBootstrap).GetMethod(
            "Initialize", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;

        Assert.NotNull(initialize);
        Assert.Null(System.Attribute.GetCustomAttribute(
            initialize, typeof(System.Runtime.CompilerServices.ModuleInitializerAttribute)));
    }

    [Theory]
    [InlineData(false, false, null, null, "None")]
    [InlineData(true, false, null, null, "Vulkan")]
    [InlineData(true, true, 12.0, "32.0.16.1714", "Cuda13")]
    [InlineData(true, true, 12.0, "32.0.15.5710", "None")]
    [InlineData(true, true, 8.9, "32.0.16.1714", "None")]
    [InlineData(true, true, null, "32.0.16.1714", "None")]
    public void Bundled_runtime_is_selected_only_for_the_supported_hardware(
        bool inventoryAvailable,
        bool hasNvidiaAdapter,
        double? computeCapability,
        string? driverVersion,
        string expected)
    {
        Assert.Equal(expected, BundledBaselineRuntimeBootstrap.SelectRuntimeTarget(
            inventoryAvailable, hasNvidiaAdapter, computeCapability, driverVersion).ToString());
    }
    [Fact]
    public void Baseline_bootstrap_uses_the_canonical_runtime_root_and_keeps_payload_verification()
    {
        const string relative = "src/PaRuX.Server/BundledBaselineRuntimeBootstrap.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = source.IndexOf("private static void InstallBaseline(", StringComparison.Ordinal);
        int target = source.IndexOf("string root = LocalAiPaths.Root;", StringComparison.Ordinal);
        int verify = source.IndexOf("BundledPayload(", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && begin < target && target < verify);
        Assert.DoesNotContain("ResolveLocalAiRoot(", source);
        Assert.DoesNotContain("GetFolderPath(", source);
        Assert.DoesNotContain("localai-paths.json", source);
    }
    [Fact]
    public void The_baseline_stages_and_verifies_only_the_listed_payload_before_moving_it_into_place()
    {
        const string relative = "src/PaRuX.Server/BundledBaselineRuntimeBootstrap.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int stage = source.IndexOf("StageVerifiedBundledPayload(source, manifest, payloadRelative, requiredFiles, temp);", StringComparison.Ordinal);
        int publish = source.IndexOf("Directory.Move(temp, target);", StringComparison.Ordinal);
        Assert.True(stage >= 0 && stage < publish);
        Assert.Contains("foreach (var file in plan)", source);
        Assert.Contains("SHA256.HashData(copied)", source);
        Assert.DoesNotContain("CopyDirectory(source, temp)", source);
    }
    [Theory]
    [InlineData("ordinary")]
    [InlineData("case collision")]
    [InlineData("duplicate")]
    [InlineData("invalid bytes")]
    public void Actual_staging_copies_only_verified_inventory(string scenario)
    {
        const string prefix = "runtime-baseline/fixture";
        string work = Path.Combine(Path.GetTempPath(), "parux-baseline-fixture-" + Guid.NewGuid().ToString("N"));
        string source = Path.Combine(work, "source");
        string staging = Path.Combine(work, "staging");
        string manifest = Path.Combine(work, "manifest.json");
        Directory.CreateDirectory(Path.Combine(source, "notes"));
        try
        {
            byte[] expected = [1, 2, 3];
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(expected));
            File.WriteAllBytes(Path.Combine(source, "listed.bin"), expected);
            File.WriteAllBytes(Path.Combine(source, "notes", "license.txt"), expected);
            File.WriteAllBytes(Path.Combine(source, "unlisted.bin"), [7, 8, 9]);
            var files = new List<object>
            {
                new { path = prefix + "/listed.bin", sizeBytes = 3, sha256 = scenario == "invalid bytes" ? new string('0', 64) : hash },
                new { path = prefix + "/notes/license.txt", sizeBytes = 3, sha256 = hash }
            };
            if (scenario is "case collision" or "duplicate")
                files.Add(new { path = prefix + (scenario == "case collision" ? "/LISTED.BIN" : "/listed.bin"), sizeBytes = 3, sha256 = hash });
            File.WriteAllText(manifest, System.Text.Json.JsonSerializer.Serialize(new { schemaVersion = 1, files }));

            void Stage() => BundledBaselineRuntimeBootstrap.StageVerifiedBundledPayload(source, manifest, prefix, ["listed.bin"], staging);
            if (scenario == "ordinary")
            {
                Stage();
                Assert.Equal(expected, File.ReadAllBytes(Path.Combine(staging, "listed.bin")));
                Assert.Equal(expected, File.ReadAllBytes(Path.Combine(staging, "notes", "license.txt")));
                Assert.False(File.Exists(Path.Combine(staging, "unlisted.bin")));
            }
            else
            {
                Assert.Throws<InvalidDataException>(Stage);
            }
        }
        finally { Directory.Delete(work, recursive: true); }
    }
    [Theory]
    [InlineData("schemaVersion", "duplicate")]
    [InlineData("schemaVersion", "case-only")]
    [InlineData("schemaVersion", "mixed")]
    [InlineData("files", "duplicate")]
    [InlineData("files", "case-only")]
    [InlineData("files", "mixed")]
    [InlineData("path", "duplicate")]
    [InlineData("path", "case-only")]
    [InlineData("path", "mixed")]
    [InlineData("sizeBytes", "duplicate")]
    [InlineData("sizeBytes", "case-only")]
    [InlineData("sizeBytes", "mixed")]
    [InlineData("sha256", "duplicate")]
    [InlineData("sha256", "case-only")]
    [InlineData("sha256", "mixed")]
    public void Manifest_inventory_members_are_canonical_and_unique_in_their_exact_scope(string field, string spelling)
    {
        const string prefix = "runtime-baseline/fixture";
        string work = Path.Combine(Path.GetTempPath(), "parux-manifest-scope-" + Guid.NewGuid().ToString("N"));
        string source = Path.Combine(work, "source");
        Directory.CreateDirectory(source);
        try
        {
            byte[] expected = [1, 2, 3];
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(expected));
            File.WriteAllBytes(Path.Combine(source, "listed.bin"), expected);
            const char quote = (char)34;
            string Key(string name, string value) => $"{quote}{name}{quote}:{value}";
            string Member(string name, string value)
            {
                if (name != field) return Key(name, value);
                var alias = char.ToUpperInvariant(name[0]) + name[1..];
                return spelling switch
                {
                    "duplicate" => Key(name, value) + "," + Key(name, value),
                    "case-only" => Key(alias, value),
                    _ => Key(name, value) + "," + Key(alias, value)
                };
            }

            string row = "{" + Member("path", $"{quote}{prefix}/listed.bin{quote}") + "," +
                Member("sizeBytes", "3") + "," + Member("sha256", $"{quote}{hash}{quote}") + "}";
            string manifest = Path.Combine(work, "manifest.json");
            File.WriteAllText(manifest, "{" + Member("schemaVersion", "1") + "," + Member("files", "[" + row + "]") + "}");
            string stage = Path.Combine(work, spelling);
            Assert.Throws<InvalidDataException>(() =>
                BundledBaselineRuntimeBootstrap.StageVerifiedBundledPayload(source, manifest, prefix, ["listed.bin"], stage));
            Assert.False(Directory.Exists(stage));
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    [Fact]
    public void Unrelated_manifest_extensions_are_not_interpreted_as_inventory_members()
    {
        const string prefix = "runtime-baseline/fixture";
        string work = Path.Combine(Path.GetTempPath(), "parux-manifest-extension-" + Guid.NewGuid().ToString("N"));
        string source = Path.Combine(work, "source");
        Directory.CreateDirectory(source);
        try
        {
            byte[] expected = [4, 5, 6];
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(expected));
            File.WriteAllBytes(Path.Combine(source, "listed.bin"), expected);
            var manifest = Path.Combine(work, "manifest.json");
            File.WriteAllText(manifest, $$"""
                {"schemaVersion":1,"extra":{"FILES":[],"files":[]},"files":[
                  {"path":"runtime-baseline/other/missing.bin","Sha256":"ignored"},
                  {"path":"{{prefix}}/listed.bin","sizeBytes":3,"sha256":"{{hash}}","extra":{"SizeBytes":9} }
                ]}
                """);
            string stage = Path.Combine(work, "stage");
            BundledBaselineRuntimeBootstrap.StageVerifiedBundledPayload(source, manifest, prefix, ["listed.bin"], stage);
            Assert.Equal(expected, File.ReadAllBytes(Path.Combine(stage, "listed.bin")));
            Assert.Single(Directory.GetFileSystemEntries(stage));
        }
        finally { Directory.Delete(work, recursive: true); }
    }
}
