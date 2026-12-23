using System.Text;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StarterRuntimePackageConsensusTests
{
    private const string Architecture = "fixture-family";

    [Theory]
    [InlineData("unanimous", true)]
    [InlineData("third-cpu", true)]
    [InlineData("family-1.5-only", false)]
    [InlineData("message-not-entry", false)]
    [InlineData("missing-core", false)]
    [InlineData("not-an-executable-package", false)]
    [InlineData("addon-only", false)]
    [InlineData("duplicate-backend", false)]
    [InlineData("same-package", false)]
    [InlineData("unknown-file-identity", false)]
    [InlineData("same-file-identity", false)]
    [InlineData("unmanaged", false)]
    [InlineData("unknown-source", false)]
    [InlineData("expired-source", false)]
    [InlineData("gaming", false)]
    [InlineData("gaming-shutdown-pending", false)]
    [InlineData("unknown-status", false)]
    public void The_existing_scoped_fit_is_actionable_only_under_independent_managed_family_agreement(string scenario, bool eligible)
    {
        using var onDisk = new Packages();
        var components = onDisk.Components.ToList();
        string? reportedArchitecture = Architecture;
        var seen = DateTime.UtcNow;
        switch (scenario)
        {
            case "third-cpu": components.Add(onDisk.Create("cpu", "llama-server-cpu", 7)); break;
            case "family-1.5-only": onDisk.RewriteSecond("\0fixture-family-1.5\0"); break;
            case "message-not-entry": onDisk.RewriteSecond("\0unsupported fixture-family error\0"); break;
            case "missing-core": File.Delete(onDisk.SecondCore); break;
            case "not-an-executable-package": File.WriteAllBytes(components[1].Path!, [0, 3]); break;
            case "addon-only":
                File.Move(onDisk.SecondCore, onDisk.SecondCore + ".addon");
                onDisk.RewriteSecond("\0another-family\0");
                break;
            case "duplicate-backend": components[1].Id = components[0].Id; break;
            case "same-package": components[1].Path = components[0].Path; break;
            case "unknown-file-identity": onDisk.HideSecondCoreIdentity = true; break;
            case "same-file-identity": onDisk.AliasSecondCoreIdentity = true; break;
            case "unmanaged": components[1].Ownership = ComponentOwnership.USER_MANAGED; break;
            case "unknown-source": reportedArchitecture = "another-family"; break;
            case "expired-source": seen = seen.AddDays(-2); break;
        }
        var runtime = InstalledRuntimeResolver.ResolveForStarter(components, _ => throw new InvalidOperationException("No backend may be selected."));
        string revision = new('a', 40), file = "fixture-8b.Q4_K_M.gguf", repo = "fixture/8b-model";
        var row = new ModelDiscoveryCandidate
        {
            Key = ModelDiscoveryIdentity.Key(repo, revision, file),
            RepoId = repo, Revision = revision, RepoFilePath = file,
            PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(repo, revision, file),
            DeclaredSizeBytes = 2L * 1024 * 1024 * 1024, DeclaredSha256 = new('b', 64),
            DeclaredLicense = "apache-2.0", PublicUngatedVerified = true,
            DeclaredArchitecture = reportedArchitecture,
            LastSeenUtc = seen, FirstSeenUtc = seen
        };
        var advice = FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            DiscoveryFirst = true, OfflineMode = false, DiscoveryCatalog = new()
            { LastSuccessUtc = seen, LastBroadSuccessUtc = seen, Candidates = [row] },
            Runtime = runtime, RuntimeStarterFileIdentity = onDisk.ReadIdentity, RuntimeStarterClock = static () => 10,
            Status = scenario == "unknown-status" ? null : new RuntimeManagerStatus
            {
                RamTotalBytes = 16L * 1024 * 1024 * 1024, GamingActive = scenario == "gaming",
                GamingShutdownPending = scenario == "gaming-shutdown-pending"
            },
            Inventory = new GpuInventoryStatus { Available = true, Source = "inert" },
        });
        var candidate = Assert.Single(advice.Candidates);
        Assert.Equal(scenario == "unknown-status" ? null : eligible ? "Satisfied" : "Unverified", candidate.RuntimeRequirementState);
        Assert.Equal(eligible, advice.RecommendedId == candidate.Model.Id);
        Assert.Equal(eligible, FirstModelStarterEligibility.CanRecommend(candidate));
        if (scenario == "unknown-status") Assert.Empty(candidate.Model.ProviderFiles);
        else Assert.Equal(file, Assert.Single(candidate.Model.ProviderFiles).Path);
        Assert.False(candidate.Model.HasVisionProjector);
        Assert.False(candidate.HasComparableBenchmark);
        Assert.DoesNotContain(onDisk.Path, System.Text.Json.JsonSerializer.Serialize(advice));
        if (eligible) Assert.Contains("exact execution is not verified", candidate.RuntimeRequirementMessage!);
    }

    [Fact]
    public void One_advice_memo_reuses_a_held_family_scan_but_the_next_advice_never_uses_old_bytes()
    {
        using var onDisk = new Packages();
        using (var snapshot = Assert.IsType<RuntimeStarterPackageConsensus>(RuntimeStarterPackageConsensus.Capture(
            onDisk.Executables, onDisk.ReadIdentity, static () => 10)))
        {
            Assert.True(snapshot.AllList(Architecture));
            Assert.Null(RuntimeStarterPackageConsensus.Capture(onDisk.Executables, onDisk.ReadIdentity, static () => 10));
            Assert.NotNull(onDisk.HeldSecondCore);
            onDisk.HeldSecondCore!.Position = 3;
            Assert.True(snapshot.AllList(Architecture));
            Assert.Equal(3, onDisk.HeldSecondCore.Position);
        }

        long oldSize = new FileInfo(onDisk.SecondCore).Length;
        DateTime oldStamp = File.GetLastWriteTimeUtc(onDisk.SecondCore);
        onDisk.RewriteSecond("\0another-family\0");
        File.SetLastWriteTimeUtc(onDisk.SecondCore, oldStamp);
        Assert.Equal(oldSize, new FileInfo(onDisk.SecondCore).Length);
        using var fresh = Assert.IsType<RuntimeStarterPackageConsensus>(RuntimeStarterPackageConsensus.Capture(
            onDisk.Executables, onDisk.ReadIdentity, static () => 10));
        Assert.False(fresh.AllList(Architecture));
    }

    [Theory]
    [InlineData("rebound")]
    [InlineData("expired")]
    [InlineData("backward-clock")]
    public void A_retired_advice_scope_never_reuses_its_positive(string change)
    {
        using var onDisk = new Packages();
        long clock = 100;
        using var snapshot = Assert.IsType<RuntimeStarterPackageConsensus>(RuntimeStarterPackageConsensus.Capture(
            onDisk.Executables, onDisk.ReadIdentity, () => clock));
        Assert.True(snapshot.AllList(Architecture));
        if (change == "rebound") onDisk.RebindSecondCoreIdentity = true;
        if (change == "expired") clock = 801;
        if (change == "backward-clock") clock = 99;
        Assert.False(snapshot.AllList(Architecture));
        Assert.False(snapshot.IsCurrent());

        // Going back to the original apparent condition cannot revive this advice.
        onDisk.RebindSecondCoreIdentity = false;
        clock = 100;
        Assert.False(snapshot.AllList(Architecture));
    }

    [Fact]
    public void When_a_scan_cannot_admit_bytes_it_does_not_read_even_the_first_block()
    {
        using var onDisk = new Packages();
        using var core = new FileStream(onDisk.SecondCore, FileMode.Open, FileAccess.Read, FileShare.Read);
        int requested = 0;
        Assert.Null(LlamaRuntimeArchitectureSupport.ContainsHeldStarterFamily(core, Architecture, bytes =>
        { requested += bytes; return false; }));
        Assert.Equal(70_000, requested);
        Assert.Equal(0, core.Position);
    }

    private sealed class Packages : IDisposable
    {
        internal readonly string Path = Directory.CreateTempSubdirectory("parux-runtime-consensus-").FullName;
        internal readonly ComponentStatus[] Components;
        internal FileStream? HeldSecondCore;
        internal bool HideSecondCoreIdentity, AliasSecondCoreIdentity, RebindSecondCoreIdentity;
        internal string[] Executables => Components.Select(component => component.Path!).ToArray();
        internal string SecondCore => System.IO.Path.Combine(Path, "vulkan", "llama.dll");

        internal Packages()
        {
            Components = [Create("cuda", "llama-server-cuda", 1), Create("vulkan", "llama-server-vulkan", 3)];
        }

        internal ComponentStatus Create(string directory, string component, byte marker)
        {
            string root = System.IO.Path.Combine(Path, directory);
            Directory.CreateDirectory(root);
            string server = System.IO.Path.Combine(root, "llama-server.exe");
            Write(server, "\0fixture-exe\0", marker);
            Write(System.IO.Path.Combine(root, "llama.dll"), "\0" + Architecture + "\0", (byte)(marker + 1));
            return new() { Id = component, Detected = true, Ownership = ComponentOwnership.PARUX_MANAGED, Path = server };
        }

        internal void RewriteSecond(string token)
        {
            HeldSecondCore = null;
            Write(SecondCore, token, 4);
        }

        private static void Write(string file, string token, byte marker)
        {
            byte[] data = new byte[70_000];
            data[0] = (byte)'M';
            data[1] = (byte)'Z';
            data[2] = marker;
            Encoding.ASCII.GetBytes(token).CopyTo(data, 32);
            File.WriteAllBytes(file, data);
        }

        internal ExactCandidateFileId? ReadIdentity(FileStream stream, string path)
        {
            Span<byte> marker = stackalloc byte[1];
            if (RandomAccess.Read(stream.SafeFileHandle, marker, 2) != marker.Length) return null;
            if (path == SecondCore)
            {
                HeldSecondCore ??= stream;
                if (HideSecondCoreIdentity) return null;
                if (AliasSecondCoreIdentity) return new(1, 2, 0);
                if (RebindSecondCoreIdentity && !ReferenceEquals(HeldSecondCore, stream)) return new(1, 9, 0);
            }
            return new(1, marker[0], 0);
        }

        public void Dispose() => Directory.Delete(Path, true);
    }
}
