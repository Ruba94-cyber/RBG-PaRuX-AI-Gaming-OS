using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaCompanionEmptyOccupancyTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-companion-occupancy-");
    private static readonly MediaCompanionRegistry Registry = MediaCompanionRegistry.Shipped;
    private static readonly RegistryFamily Family = Registry.FindFamily("wan2.2-14b")!;
    private static readonly RegistryCompanion Expert = Family.Companions.Single(c => c.Role == "diffusion_model");
    private const string Checkpoint = "wan2.2_t2v_high_noise_14B_fp8_scaled.safetensors";

    [Fact]
    public void Empty_exact_file_blocks_fetch_but_an_unoccupied_name_is_fetchable()
    {
        string folder = Directory.CreateDirectory(Path.Combine(_root.FullName, Expert.Folder)).FullName;
        Assert.True(Plan(Scan(folder)).Installable);
        string path = Path.Combine(folder, Expert.FileName);
        File.WriteAllBytes(path, []);
        MediaCompanionPlan occupied = Plan(Scan(folder));
        MediaCompanionItem item = Assert.Single(occupied.Missing);
        Assert.Equal("size_mismatch", item.State);
        Assert.Equal(0L, item.InstalledSizeBytes);
        Assert.Contains("empty", item.Why, StringComparison.OrdinalIgnoreCase);
        Assert.False(occupied.Installable);
        Assert.NotEqual(Plan([]).PlanHash, occupied.PlanHash);
        Assert.Equal(0L, new FileInfo(path).Length);
    }

    [Fact]
    public void A_zero_byte_case_alias_is_not_hidden_by_a_positive_observation()
    {
        string folder = Directory.CreateDirectory(Path.Combine(_root.FullName, Expert.Folder)).FullName;
        string alias = Expert.FileName.ToUpperInvariant();
        File.WriteAllBytes(Path.Combine(folder, alias), []);
        IReadOnlyList<InstalledComfyFile> observed = Scan(folder);
        Assert.Equal(alias, Assert.Single(observed).Name);

        // A case-sensitive folder can expose both names; supply the second
        // physical observation without depending on host filesystem casing.
        MediaCompanionPlan occupied = Plan(observed.Append(new InstalledComfyFile(
            Expert.FileName.ToLowerInvariant(), Expert.Source.SizeBytes!.Value)).ToArray());
        Assert.False(occupied.Installable);
        Assert.Equal("ambiguous", Assert.Single(occupied.Missing).State);
    }

    [Fact]
    public void Unique_positive_exact_file_keeps_its_observed_name()
    {
        string alias = Expert.FileName.ToUpperInvariant();
        MediaCompanionPlan plan = Plan([new InstalledComfyFile(alias, Expert.Source.SizeBytes!.Value)]);
        Assert.Empty(plan.Missing);
        Assert.True(plan.Installable);
        Assert.Equal(alias, Assert.Single(plan.Companions, c => c.Role == Expert.Role).FileName);
    }

    private IReadOnlyList<InstalledComfyFile> Scan(string folder) =>
        MediaCompanionResolver.ScanFolders(_root.FullName, [Path.GetFileName(folder)])[Expert.Folder];

    private static MediaCompanionPlan Plan(IReadOnlyList<InstalledComfyFile> observed) =>
        MediaCompanionResolver.BuildPlan("video", Checkpoint,
            new(Family.Id, Family.DisplayName, "supported", null, false, false, 1),
            Registry, Family.Companions.ToDictionary(c => c.Folder,
                c => (IReadOnlyList<InstalledComfyFile>)(c == Expert ? observed :
                    [new InstalledComfyFile(c.FileName, c.Source.SizeBytes!.Value)]), StringComparer.Ordinal));

    public void Dispose() => _root.Delete(true);
}
