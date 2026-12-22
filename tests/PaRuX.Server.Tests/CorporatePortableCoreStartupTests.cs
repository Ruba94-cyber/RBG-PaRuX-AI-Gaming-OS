using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporatePortableCoreStartupTests
{
    [Theory]
    [InlineData("PaRuX.Server.exe")]
    [InlineData("PaRuX.Server.dll")]
    [InlineData("PaRuX.Server.deps.json")]
    [InlineData("PaRuX.Server.runtimeconfig.json")]
    [InlineData("hostfxr.dll")]
    [InlineData("hostpolicy.dll")]
    [InlineData("coreclr.dll")]
    [InlineData("System.Private.CoreLib.dll")]
    public void Missing_or_wrong_type_fixed_core_member_refuses_the_exact_corporate_bundle(string member)
    {
        Check(member, null, CorporatePortableCoreFiles.Incomplete);
        Check(member, FileAttributes.Directory, CorporatePortableCoreFiles.Incomplete);
        Check(member, FileAttributes.ReparsePoint, CorporatePortableCoreFiles.Unconfirmed);
        Check(member, FileAttributes.Offline, CorporatePortableCoreFiles.Unconfirmed);
        Check(member, (FileAttributes)0x00400000, CorporatePortableCoreFiles.Unconfirmed);
    }

    [Fact]
    public void Ordinary_bundle_passes_but_redirected_child_is_not_traversed()
    {
        Check(null, null, CorporatePortableCoreFiles.Present);
        var app = TestAppDirectory();
        var child = Path.Combine(app, "PaRuX.Server");
        var executable = Path.Combine(child, "PaRuX.Server.exe");
        var reads = new List<string>();
        var status = CorporatePortableCoreStartup.Observe(app, executable, path =>
        {
            reads.Add(path);
            if (path == child) return FileAttributes.Directory | FileAttributes.ReparsePoint;
            return path == Path.Combine(app, CorporateMode.MarkerFileName) ? FileAttributes.Normal : FileAttributes.Directory;
        });
        Assert.Equal(CorporatePortableCoreFiles.Unconfirmed, status);
        Assert.DoesNotContain(reads, path => path.StartsWith(child + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    [Fact]
    public void Explicitly_different_or_unmarked_old_layouts_are_not_intercepted()
    {
        var app = TestAppDirectory();
        var executable = Path.Combine(app, "different", "PaRuX.Server.exe");
        Assert.Equal(CorporatePortableCoreFiles.NotApplicable,
            CorporatePortableCoreStartup.Observe(app, executable, _ => throw new InvalidOperationException()));
        Assert.Equal(CorporatePortableCoreFiles.NotApplicable,
            CorporatePortableCoreStartup.Observe(app, Path.Combine(app, "PaRuX.Server", "PaRuX.Server.exe"), path =>
                Path.GetFileName(path) == CorporateMode.MarkerFileName ? throw new FileNotFoundException() : FileAttributes.Directory));
    }

    [Fact]
    public void Marker_retirement_during_the_ordinary_member_observation_refuses_dispatch()
    {
        var app = TestAppDirectory();
        var child = Path.Combine(app, "PaRuX.Server");
        int marks = 0;
        var status = CorporatePortableCoreStartup.Observe(app, Path.Combine(child, "PaRuX.Server.exe"), path =>
        {
            if (path == Path.Combine(app, CorporateMode.MarkerFileName))
                return ++marks == 1 ? FileAttributes.Normal : throw new FileNotFoundException();
            return Path.GetDirectoryName(path) == child ? FileAttributes.Normal : FileAttributes.Directory;
        });
        Assert.Equal(CorporatePortableCoreFiles.Unconfirmed, status);
    }

    private static void Check(string? changed, FileAttributes? attributes, CorporatePortableCoreFiles expected)
    {
        string app = TestAppDirectory();
        var child = Path.Combine(app, "PaRuX.Server");
        var actual = CorporatePortableCoreStartup.Observe(app, Path.Combine(child, "PaRuX.Server.exe"), path =>
        {
            if (Path.GetDirectoryName(path) != child)
                return path == Path.Combine(app, CorporateMode.MarkerFileName) ? FileAttributes.Normal : FileAttributes.Directory;
            if (Path.GetFileName(path) != changed) return FileAttributes.Normal;
            return attributes ?? throw new FileNotFoundException();
        });
        Assert.Equal(expected, actual);
    }

    private static string TestAppDirectory() => Path.Combine(Path.GetTempPath(), "fixture-parux-core-companions", "app");
}
