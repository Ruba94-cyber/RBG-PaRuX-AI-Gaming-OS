using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateLegacyStarterInventoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-corporate-legacy-").FullName;

    [Fact]
    public void Oversize_legacy_inventory_stops_before_probing_any_model_and_does_not_pick_a_partial_winner()
    {
        string earliest = MakeModel("A.gguf");
        int observed = 0;
        var probes = new List<string>();
        IEnumerable<string> Inventory(string folder)
        {
            Assert.Equal(_root, folder);
            for (int i = 0; i < CorporateOfflineReadiness.MaximumLegacyStarterCandidates + 4; i++)
            {
                observed++;
                yield return i == 0 ? earliest : Path.Combine(folder, $"other{i:D3}.gguf");
            }
        }
        var actual = CorporateOfflineReadiness.ObserveChatModelCandidate(_root, path =>
        {
            probes.Add(path);
            return File.GetAttributes(path);
        }, Inventory);

        Assert.Equal(CorporateOfflineReadiness.MaximumLegacyStarterCandidates + 1, observed);
        Assert.Null(actual.Candidate);
        Assert.Equal(LegacyStarterInventory.LimitExceeded, actual.LegacyInventory);
        Assert.False(actual.PinnedUnavailable);
        Assert.False(actual.LocationUnconfirmed);
        Assert.DoesNotContain(probes, path => path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Case_aliases_are_never_probed_and_do_not_hide_an_independent_legacy_model(
        bool includeIndependent, bool reverse)
    {
        // Only one alias has actual bytes so the fixture works even on case-insensitive hosts.
        // An observed competing name is sufficient to withhold both from automatic choice.
        string upper = MakeModel("A.gguf");
        string lower = Path.Combine(_root, "a.gguf");
        string independent = MakeModel("Z.gguf");
        string[] candidates = includeIndependent ? [upper, lower, independent] : [upper, lower];
        List<string> observed = [];
        var actual = CorporateOfflineReadiness.ObserveChatModelCandidate(_root, path =>
        {
            observed.Add(path);
            return File.GetAttributes(path);
        }, _ => reverse ? candidates.Reverse() : candidates);
        Assert.Equal(includeIndependent ? independent : null, actual.Candidate);
        Assert.Equal(includeIndependent ? LegacyStarterInventory.Ordinary : LegacyStarterInventory.AmbiguousNames,
            actual.LegacyInventory);
        Assert.DoesNotContain(upper, observed);
        Assert.DoesNotContain(lower, observed);
    }

    [Fact]
    public void Exact_legacy_limit_still_chooses_the_first_plausible_sorted_candidate()
    {
        string first = MakeModel("A.gguf");
        string later = MakeModel("Z.gguf");
        string[] candidates = Enumerable.Range(1, CorporateOfflineReadiness.MaximumLegacyStarterCandidates - 2)
            .Select(i => Path.Combine(_root, $"B{i:D3}.gguf")).Append(later).Append(first).ToArray();
        var actual = CorporateOfflineReadiness.ObserveChatModelCandidate(_root, enumerateLegacy: _ => candidates);
        Assert.Equal(first, actual.Candidate);
        Assert.Equal(LegacyStarterInventory.Ordinary, actual.LegacyInventory);
    }

    [Fact]
    public void Explicit_pin_preserves_selection_and_never_uses_legacy_inventory()
    {
        MakeModel("Ordinary.gguf");
        string pinned = MakeModel("Pinned.gguf");
        string marker = Path.Combine(_root, ".corporate-default-model");
        File.WriteAllText(marker, "Pinned.gguf");
        Assert.Equal(pinned, CorporateOfflineReadiness.ObserveChatModelCandidate(_root,
            enumerateLegacy: _ => throw new InvalidOperationException("No legacy scan admitted.")).Candidate);
        File.WriteAllText(marker, "Missing.gguf");
        var missing = CorporateOfflineReadiness.ObserveChatModelCandidate(_root,
            enumerateLegacy: _ => throw new InvalidOperationException("No legacy fallback admitted."));
        Assert.True(missing.PinnedUnavailable);
        Assert.Null(missing.Candidate);
    }

    [Fact]
    public void First_run_offline_preflight_distinguishes_unverified_inventory_from_missing_assets()
    {
        string models = Path.Combine(_root, "models");
        Directory.CreateDirectory(models);
        for (int i = 0; i <= CorporateOfflineReadiness.MaximumLegacyStarterCandidates; i++)
            File.WriteAllBytes(Path.Combine(models, $"fixture-{i:D3}.gguf"), []);
        var preflight = CorporateOfflineReadiness.Inspect(_root);
        string en = preflight.ToStatusText(false);
        string it = preflight.ToStatusText(true);
        Assert.False(preflight.ChatModelPresent);
        Assert.Equal(LegacyStarterInventory.LimitExceeded, preflight.LegacyChatInventory);
        Assert.Contains("Chat model UNCONFIRMED", en);
        Assert.Contains("explicitly choose an approved local GGUF", en);
        Assert.Contains("modello Chat NON CONFERMATO", it);
        Assert.Contains("scegli esplicitamente un GGUF locale approvato", it);
        Assert.Contains("Exact or Words", en);
        Assert.DoesNotContain(_root, en);
        Assert.DoesNotContain("fixture-", en);
        Assert.Equal(((string?)null, false), CorporateOfflineReadiness.FindChatModelCandidate(models));
    }

    private string MakeModel(string fileName)
    {
        string path = Path.Combine(_root, fileName);
        using var file = File.Create(path);
        file.SetLength(65_536);
        file.Write("GGUF"u8);
        return path;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
