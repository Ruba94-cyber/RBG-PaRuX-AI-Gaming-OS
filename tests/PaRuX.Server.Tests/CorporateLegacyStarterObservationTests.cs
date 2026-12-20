using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateLegacyStarterObservationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void No_root_cannot_claim_any_package_component_is_missing(bool noRoot)
    {
        static FileAttributes Unexpected(string _) => throw new InvalidOperationException();
        var report = CorporateOfflineReadiness.Inspect(noRoot ? null : "  ", Unexpected, _ => throw new InvalidOperationException());
        Assert.False(report.HasChatAssets);
        Assert.True(report.StarterModelLocationUnconfirmed);
        Assert.Equal(CorporateCpuBundleState.Unconfirmed, report.CpuBundleState);
        Assert.DoesNotContain("MISSING", report.ToStatusText(false));
        Assert.DoesNotContain("MANCANTE", report.ToStatusText(true));
    }

    [Theory]
    [InlineData("blocked")]
    [InlineData("redirected")]
    [InlineData("deferred")]
    [InlineData("disappeared")]
    [InlineData("small")]
    [InlineData("invalid header")]
    public void Legacy_leaf_without_an_alternate_does_not_infer_missing_from_an_unconfirmed_observation(string scenario)
    {
        using var root = new Fixture();
        string leaf = Path.Combine(root.Models, "Probe.gguf");
        if (scenario != "disappeared")
            WriteModel(leaf, scenario == "small" ? 5 : 70_000, scenario != "invalid header");
        var observed = CorporateOfflineReadiness.ObserveChatModelCandidate(root.Models,
            root.Reader(leaf, scenario), _ => [leaf]);
        Assert.Null(observed.Candidate);
        Assert.False(observed.PinnedUnavailable);
        bool unclear = scenario is not ("small" or "invalid header");
        Assert.Equal(unclear, observed.LegacyInventory != LegacyStarterInventory.Ordinary);
        var report = CorporateOfflineReadiness.Inspect(root.Data, root.Reader(leaf, scenario), p => new FileInfo(p).Length);
        if (scenario == "disappeared")
            return; // Real enumeration does not return this deliberately retired path.
        Assert.Contains(unclear ? "Chat model UNCONFIRMED" : "Chat model MISSING", report.ToStatusText(false));
        Assert.Contains(unclear ? "modello Chat NON CONFERMATO" : "modello Chat MANCANTE", report.ToStatusText(true));
        Assert.DoesNotContain("Probe.gguf", report.ToStatusText(false));
    }

    [Fact]
    public void A_confirmed_ordinary_alternate_keeps_its_presence_despite_an_unconfirmed_leaf()
    {
        using var root = new Fixture();
        string blocked = Path.Combine(root.Models, "A.gguf");
        string alternate = Path.Combine(root.Models, "B.gguf");
        WriteModel(blocked, 70_000, valid: true);
        WriteModel(alternate, 70_000, valid: true);
        var readiness = CorporateOfflineReadiness.Inspect(root.Data, root.Reader(blocked, "blocked"), p => new FileInfo(p).Length);
        Assert.Equal("B.gguf", readiness.StarterModelName);
        Assert.True(readiness.ChatModelPresent);
        Assert.Contains("Chat model present", readiness.ToStatusText(false));
    }

    private static void WriteModel(string path, long length, bool valid)
    {
        using var stream = File.Create(path);
        stream.SetLength(length);
        stream.Write(valid ? "GGUF"u8 : "TEST"u8);
    }

    private sealed class Fixture : IDisposable
    {
        internal string Data { get; } = Directory.CreateTempSubdirectory("px-offline-leaf-").FullName;
        internal string Models { get; }
        internal Fixture() => Models = Directory.CreateDirectory(Path.Combine(Data, "models")).FullName;
        internal Func<string, FileAttributes> Reader(string leaf, string label) => path =>
            path != leaf ? File.GetAttributes(path) : label switch
            {
                "blocked" => throw new UnauthorizedAccessException(),
                "redirected" => FileAttributes.ReparsePoint,
                "deferred" => FileAttributes.Offline,
                "disappeared" => FileAttributes.Normal,
                _ => File.GetAttributes(path)
            };
        public void Dispose() => Directory.Delete(Data, recursive: true);
    }
}
