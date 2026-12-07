using System.IO.Compression;
using System.Text;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManagedSearxngServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-searxng-" + Guid.NewGuid().ToString("N"));

    public ManagedSearxngServiceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Zip(params string[] entries)
    {
        string path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".zip");
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (string name in entries)
        {
            using Stream stream = zip.CreateEntry(name).Open();
            stream.Write(Encoding.UTF8.GetBytes("x"));
        }
        return path;
    }

    [Fact]
    public void Only_the_package_and_licence_are_unpacked_and_names_windows_cannot_create_are_skipped()
    {
        string target = Path.Combine(_dir, "src");
        ManagedSearxngService.ExtractSource(Zip(
            "searxng-abc/searx/webapp.py", "searxng-abc/LICENSE", "searxng-abc/utils/templates/searxng.conf:socket",
            "searxng-abc/searx/bad:name.py", "searxng-abc/manage"), target);

        Assert.Equal(new[] { "LICENSE", Path.Combine("searx", "webapp.py") },
            Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(target, f)).OrderBy(f => f, StringComparer.Ordinal));
    }

    [Fact]
    public void An_entry_that_leaves_the_folder_is_refused()
    {
        string target = Path.Combine(_dir, "src");
        Assert.Throws<InvalidDataException>(() =>
            ManagedSearxngService.ExtractSource(Zip("searxng-abc/searx/../../escaped.py"), target));
        Assert.False(File.Exists(Path.Combine(_dir, "escaped.py")));
    }

    [Fact]
    public void Settings_bind_loopback_only_and_enable_json()
    {
        string yaml = ManagedSearxngService.BuildSettings(4321, "abc");

        Assert.Contains("bind_address: \"127.0.0.1\"", yaml, StringComparison.Ordinal);
        Assert.Contains("port: 4321", yaml, StringComparison.Ordinal);
        Assert.Contains("- json", yaml, StringComparison.Ordinal);
        Assert.Contains("enable_metrics: false", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("contact_url", yaml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Nothing_is_installed_or_started_until_the_owner_asks()
    {
        using var engine = new ManagedSearxngService(Path.Combine(_dir, "engine"));

        Assert.False(engine.IsInstalled);
        Assert.Equal("not_installed", engine.GetStatus().State);
        Assert.False(engine.GetStatus().CanRemove);
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.EnsureRunningAsync(CancellationToken.None));
        Assert.False(Directory.Exists(Path.Combine(_dir, "engine")));
    }

    [Fact]
    public async Task A_half_finished_install_is_not_reported_as_installed_and_can_be_removed()
    {
        string root = Path.Combine(_dir, "engine");
        Directory.CreateDirectory(Path.Combine(root, "src", "searx"));
        File.WriteAllText(Path.Combine(root, "src", "searx", "webapp.py"), "x");
        File.WriteAllText(Path.Combine(root, "installed-commit.txt.pending"), ManagedSearxngService.Commit);
        using var engine = new ManagedSearxngService(root);

        Assert.False(engine.IsInstalled);
        Assert.True(engine.GetStatus().CanRemove);
        await engine.RemoveAsync(CancellationToken.None);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void The_dependency_lock_ships_fully_hash_pinned()
    {
        int count = ManagedRequirementLocks.Validate(Path.Combine(AppContext.BaseDirectory, "managed-locks", "searxng.lock.txt"));

        Assert.True(count > 20, "locked requirements: " + count);
    }
}
