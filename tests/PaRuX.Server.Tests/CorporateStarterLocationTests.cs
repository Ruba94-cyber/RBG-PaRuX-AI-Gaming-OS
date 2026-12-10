using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateStarterLocationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-starter-").FullName;
    private string Data => Path.Combine(_root, "data");
    private string Models => Path.Combine(Data, "models");
    private string Foreign => Path.Combine(_root, "foreign");

    [Fact]
    public void Ordinary_pin_and_missing_location_remain_distinct()
    {
        Directory.CreateDirectory(Data);
        Assert.False(CorporateOfflineReadiness.Inspect(Data).StarterModelLocationUnconfirmed);
        Directory.CreateDirectory(Models);
        var model = Path.Combine(Models, "Starter.gguf");
        WriteModel(model);
        File.WriteAllText(Path.Combine(Models, ".corporate-default-model"), "Starter.gguf");
        Assert.Equal((model, false), CorporateOfflineReadiness.FindChatModelCandidate(Models));
        Assert.Equal("Starter.gguf", CorporateOfflineReadiness.Inspect(Data).StarterModelName);
    }

    [Fact]
    public void Non_directory_model_location_is_unconfirmed_not_missing()
    {
        Directory.CreateDirectory(Data);
        File.WriteAllText(Models, "not a folder");
        AssertUnconfirmed(Data, Models);
    }

    [UnixFixtureFact]
    public void Redirected_models_folder_is_unconfirmed_even_with_readable_pin()
    {
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Foreign);
        WriteModel(Path.Combine(Foreign, "Starter.gguf"));
        File.WriteAllText(Path.Combine(Foreign, ".corporate-default-model"), "Starter.gguf");
        Directory.CreateSymbolicLink(Models, Foreign);

        AssertUnconfirmed(Data, Models + Path.DirectorySeparatorChar);
    }

    [UnixFixtureFact]
    public void Redirected_data_ancestor_is_unconfirmed_even_with_ordinary_models_child()
    {
        Directory.CreateDirectory(Path.Combine(Foreign, "models"));
        WriteModel(Path.Combine(Foreign, "models", "Starter.gguf"));
        Directory.CreateSymbolicLink(Data, Foreign);

        AssertUnconfirmed(Data, Models);
    }

    [UnixFixtureFact]
    public void Redirected_pinned_model_never_selects_ordinary_alternate()
    {
        Directory.CreateDirectory(Models);
        Directory.CreateDirectory(Foreign);
        var outside = Path.Combine(Foreign, "Starter.gguf");
        WriteModel(outside);
        WriteModel(Path.Combine(Models, "Alternative.gguf"));
        File.CreateSymbolicLink(Path.Combine(Models, "Starter.gguf"), outside);
        File.WriteAllText(Path.Combine(Models, ".corporate-default-model"), "Starter.gguf");

        Assert.Equal(((string?)null, true), CorporateOfflineReadiness.FindChatModelCandidate(Models));
        var readiness = CorporateOfflineReadiness.Inspect(Data);
        Assert.True(readiness.PinnedChatModelUnavailable);
        Assert.False(readiness.StarterModelLocationUnconfirmed);
        Assert.Null(readiness.StarterModelName);
    }

    [UnixFixtureFact]
    public void Unpinned_legacy_scan_skips_redirected_and_dangling_model_leaves()
    {
        Directory.CreateDirectory(Models);
        Directory.CreateDirectory(Foreign);
        var outside = Path.Combine(Foreign, "outside.gguf");
        WriteModel(outside);
        File.CreateSymbolicLink(Path.Combine(Models, "a-redirected.gguf"), outside);
        File.CreateSymbolicLink(Path.Combine(Models, "b-dangling.gguf"), outside + ".missing");
        var local = Path.Combine(Models, "z-local.gguf");
        WriteModel(local);

        Assert.Equal((local, false), CorporateOfflineReadiness.FindChatModelCandidate(Models));
        Assert.Equal("z-local.gguf", CorporateOfflineReadiness.Inspect(Data).StarterModelName);
    }

    // On Windows the link fixture may require privileges. Native reparse
    // acceptance is a separate gate, never an empty passing managed test.
    private sealed class UnixFixtureFactAttribute : FactAttribute
    {
        public UnixFixtureFactAttribute()
        {
            if (OperatingSystem.IsWindows())
                Skip = "Requires a symlink fixture; native Windows reparse acceptance is separate.";
        }
    }

    private static void AssertUnconfirmed(string data, string models)
    {
        Assert.Equal(((string?)null, false), CorporateOfflineReadiness.FindChatModelCandidate(models));
        var readiness = CorporateOfflineReadiness.Inspect(data);
        Assert.False(readiness.ChatModelPresent);
        Assert.True(readiness.StarterModelLocationUnconfirmed);
        Assert.False(readiness.PinnedChatModelUnavailable);
        Assert.Contains("Chat model UNCONFIRMED", readiness.ToStatusText(false));
        Assert.Contains("modello Chat NON CONFERMATO", readiness.ToStatusText(true));
        Assert.False(readiness.ToStatusText(false).Contains(data, StringComparison.Ordinal));
    }

    private static void WriteModel(string path)
    {
        using var stream = File.Create(path);
        stream.SetLength(70_000);
        stream.Write("GGUF"u8);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
