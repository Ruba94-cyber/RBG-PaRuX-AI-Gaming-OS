using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateOfflineRootTypeTests
{
    [Theory]
    [InlineData("relative")]
    [InlineData(@"\\fixture.invalid\shared")]
    [InlineData("//fixture.invalid/shared")]
    [InlineData(@"/\fixture.invalid\shared")]
    [InlineData(@"\\?\C:\Fixture")]
    [InlineData(@"\\.\Fixture")]
    public void Relative_and_namespace_roots_are_not_probed(string path)
    {
        int probes = 0;
        CheckRefusal(path, _ => { probes++; return DriveType.Fixed; });
        Assert.Equal(0, probes);
    }

    [Theory]
    [InlineData(DriveType.Network)]
    [InlineData(DriveType.Unknown)]
    [InlineData(DriveType.NoRootDirectory)]
    public void Network_and_unconfirmed_drives_are_not_probed(DriveType drive)
    {
        string path = Path.Combine(Path.GetTempPath(), "fixture-package");
        CheckRefusal(path, root =>
        {
            Assert.Equal(Path.GetPathRoot(path), root);
            return drive;
        });
    }

    [Theory]
    [InlineData(DriveType.Fixed)]
    [InlineData(DriveType.Removable)]
    [InlineData(DriveType.Ram)]
    public void Approved_drives_keep_existing_missing_package_behavior(DriveType drive)
    {
        string path = Path.Combine(Path.GetTempPath(), "fixture-package");
        var result = CorporateOfflineReadiness.Inspect(path, _ => throw new DirectoryNotFoundException(),
            _ => throw new InvalidOperationException(), _ => drive);
        Assert.Equal(CorporateCpuBundleState.Missing, result.CpuBundleState);
        Assert.False(result.StarterModelLocationUnconfirmed);
    }

    private static void CheckRefusal(string path, Func<string, DriveType> type)
    {
        int probes = 0;
        FileAttributes Attributes(string _) { probes++; throw new DirectoryNotFoundException(); }
        long Length(string _) { probes++; throw new FileNotFoundException(); }
        var result = CorporateOfflineReadiness.Inspect(path, Attributes, Length, type);
        var starter = CorporateOfflineReadiness.ObserveChatModelCandidate(path, Attributes,
            _ => { probes++; return []; }, type);

        Assert.Equal(0, probes);
        Assert.Null(starter.Candidate);
        Assert.True(starter.LocationUnconfirmed);
        Assert.Equal(CorporateCpuBundleState.Unconfirmed, result.CpuBundleState);
        Assert.False(result.HasChatAssets || result.HasDocumentAssets);
        Assert.Contains("document semantic search UNCONFIRMED", result.ToStatusText(false));
        Assert.Contains("ricerca semantica documenti NON CONFERMATO", result.ToStatusText(true));
        Assert.DoesNotContain(path, result.ToStatusText(false));
    }
}
