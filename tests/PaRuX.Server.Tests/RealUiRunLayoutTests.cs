using System.Text.Json;
using PaRuX.UITests.Infrastructure;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RealUiRunLayoutTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-ui-test-layout-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Missing_fixture_marker_does_not_change_existing_data()
    {
        string prior = CreateFixture(marked: false);
        Assert.Throws<InvalidOperationException>(() => RealUiRunLayout.Create(_root));
        Assert.Equal("keep existing data", File.ReadAllText(prior));
        Assert.False(Directory.Exists(Path.Combine(_root, "runs")));
    }

    [Fact]
    public void A_copied_marker_or_external_model_root_is_not_allowed()
    {
        string prior = CreateFixture(marked: true);
        File.WriteAllLines(Path.Combine(_root, RealUiRunLayout.MarkerName),
            [RealUiRunLayout.MarkerVersion, Path.Combine(_root, "wrong")]);
        Assert.Throws<InvalidOperationException>(() => RealUiRunLayout.Create(_root));
        File.WriteAllLines(Path.Combine(_root, RealUiRunLayout.MarkerName), [RealUiRunLayout.MarkerVersion, _root]);
        File.WriteAllText(Path.Combine(_root, "data", "localai-paths.json"), JsonSerializer.Serialize(new { Root = _root }));
        Assert.Throws<InvalidOperationException>(() => RealUiRunLayout.Create(_root));
        Assert.Equal("keep existing data", File.ReadAllText(prior));
        Assert.False(Directory.Exists(Path.Combine(_root, "runs")));
    }

    [LinuxFixtureFact]
    public void Redirected_assets_and_run_directories_are_not_followed()
    {
        string prior = CreateFixture(marked: true);
        string external = Path.Combine(_root, "external");
        Directory.CreateDirectory(external);
        string witness = Path.Combine(external, "keep.txt");
        File.WriteAllText(witness, "outside must remain unchanged");
        string link = Path.Combine(_root, "localai", "models", "link");
        Directory.CreateSymbolicLink(link, external);
        Assert.Throws<InvalidOperationException>(() => RealUiRunLayout.Create(_root));
        Directory.Delete(link);
        Directory.CreateSymbolicLink(Path.Combine(_root, "runs"), external);
        Assert.Throws<InvalidOperationException>(() => RealUiRunLayout.Create(_root));
        Assert.Single(Directory.GetFiles(external));
        Assert.Equal("outside must remain unchanged", File.ReadAllText(witness));
        Assert.Equal("keep existing data", File.ReadAllText(prior));
    }

    [Fact]
    public void Every_run_has_fresh_data_and_state_without_deleting_the_seed_or_previous_run()
    {
        string prior = CreateFixture(marked: true);
        RealUiRunLayout first = RealUiRunLayout.Create(_root);
        string kept = Path.Combine(first.DataRoot, "keep.txt");
        File.WriteAllText(kept, "do not replace");
        RealUiRunLayout second = RealUiRunLayout.Create(_root);

        Assert.NotEqual(first.DataRoot, second.DataRoot);
        Assert.NotEqual(first.StateRoot, second.StateRoot);
        string settings = Assert.Single(Directory.GetFiles(second.DataRoot));
        using JsonDocument data = JsonDocument.Parse(File.ReadAllText(settings));
        Assert.Equal(Path.Combine(_root, "localai"), data.RootElement.GetProperty("Root").GetString());
        Assert.Empty(Directory.GetFileSystemEntries(second.StateRoot));
        Assert.Equal("keep existing data", File.ReadAllText(prior));
        Assert.Equal("do not replace", File.ReadAllText(kept));
    }

    private string CreateFixture(bool marked)
    {
        Directory.CreateDirectory(Path.Combine(_root, "localai", "models"));
        Directory.CreateDirectory(Path.Combine(_root, "localai", "runtime"));
        string data = Directory.CreateDirectory(Path.Combine(_root, "data")).FullName;
        if (marked)
            File.WriteAllLines(Path.Combine(_root, RealUiRunLayout.MarkerName), [RealUiRunLayout.MarkerVersion, _root]);
        File.WriteAllText(Path.Combine(data, "localai-paths.json"), JsonSerializer.Serialize(new { Root = Path.Combine(_root, "localai") }));
        string prior = Path.Combine(data, "existing.txt");
        File.WriteAllText(prior, "keep existing data");
        return prior;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}

internal sealed class LinuxFixtureFactAttribute : FactAttribute
{
    public LinuxFixtureFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
            Skip = "Creates Unix symbolic links; Windows reparse-point acceptance is separate.";
    }
}
