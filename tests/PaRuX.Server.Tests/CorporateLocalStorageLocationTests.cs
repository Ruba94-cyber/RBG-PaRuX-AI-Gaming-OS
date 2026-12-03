using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateLocalStorageLocationTests
{
    [Theory]
    [InlineData(@"c:\PaRuX Data\資料", DriveType.Fixed, true)]
    [InlineData(@"c:/PaRuX Data", DriveType.Removable, true)]
    [InlineData(@"c:\PaRuX Data", DriveType.Network, false)]
    [InlineData(@"c:\PaRuX Data", DriveType.Unknown, false)]
    [InlineData(@"c:\PaRuX Data", DriveType.NoRootDirectory, false)]
    [InlineData(@"c:\PaRuX Data", DriveType.CDRom, false)]
    [InlineData(@"c:\PaRuX Data", DriveType.Ram, false)]
    public void Requires_confirmed_local_volume_and_passes_only_the_drive_root(
        string path, DriveType driveType, bool expected)
    {
        var probes = new List<string>();
        bool result = PaRuXDataRoot.IsLocalWindowsPath(path, root =>
        {
            probes.Add(root);
            return driveType;
        });
        Assert.Equal(expected, result);
        Assert.Equal(new[] { @"C:\" }, probes);
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"\PaRuXData")]
    [InlineData(@"C:PaRuXData")]
    [InlineData(@"1:\PaRuXData")]
    [InlineData(@"C:\PaRuXData:other")]
    // Syntax-only placeholders: the drive probe is unreachable and uses no OS calls.
    [InlineData(@"\\placeholder\share")]
    [InlineData(@"\\?\C:\PaRuXData")]
    [InlineData(@"\\.\placeholder")]
    public void Lexically_refused_paths_never_reach_the_drive_probe(string path)
    {
        Assert.False(PaRuXDataRoot.IsLocalWindowsPath(path,
            _ => throw new InvalidOperationException("The drive probe must not run.")));
    }

    [Fact]
    public void Failed_volume_classification_does_not_admit_storage()
    {
        Assert.False(PaRuXDataRoot.IsLocalWindowsPath(@"C:\PaRuXData", _ => throw new IOException()));
        Assert.False(PaRuXDataRoot.IsLocalWindowsPath(@"C:\PaRuXData", _ => throw new UnauthorizedAccessException()));
    }

    [Fact]
    public void Unadmitted_location_stops_Core_and_Desktop_with_no_startup_receipt()
    {
        string? root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "PaRuX.sln")))
            root = Path.GetDirectoryName(root);
        Assert.NotNull(root);

        string program = File.ReadAllText(Path.Combine(root, "src", "PaRuX.Server", "Program.cs"));
        int coreRefusal = program.IndexOf("catch (CorporateStorageLocationRefusedException ex)", StringComparison.Ordinal);
        int mutex = program.IndexOf("SingleInstanceGuard.TryAcquire(", StringComparison.Ordinal);
        Assert.True(coreRefusal >= 0 && coreRefusal < mutex);
        string coreHandler = program[coreRefusal..mutex];
        Assert.Contains("Console.Error.WriteLine(ex.Message)", coreHandler);
        Assert.Contains("Environment.Exit(1)", coreHandler);
        Assert.DoesNotContain("TryWriteStartFailure", coreHandler);

        string app = File.ReadAllText(Path.Combine(root, "src", "PaRuX.App", "App.xaml.cs"));
        int desktopRefusal = app.IndexOf("catch (PaRuX.Contracts.CorporateStorageLocationRefusedException ex)", StringComparison.Ordinal);
        int otherFailure = app.IndexOf("catch (PaRuX.Contracts.CorporateDataRootUnavailableException ex)", StringComparison.Ordinal);
        Assert.True(desktopRefusal >= 0 && desktopRefusal < otherFailure);
        string desktopHandler = app[desktopRefusal..otherFailure];
        Assert.Contains("ShowStartupFailure(ex.Message)", desktopHandler);
        Assert.Contains("Environment.Exit(1)", desktopHandler);
        Assert.DoesNotContain("ReportStartupFailure", desktopHandler);
    }
}
