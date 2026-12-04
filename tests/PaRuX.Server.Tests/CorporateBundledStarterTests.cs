using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateBundledStarterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-corporate-starter-" + Guid.NewGuid().ToString("N"));
    private string Models => Path.Combine(_root, "models");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unavailable_pinned_starter_is_not_confused_with_an_automatically_selected_alternate(bool damagedFileExists)
    {
        Directory.CreateDirectory(Models);
        var alternate = Path.Combine(Models, "a-imported.gguf");
        WriteGgufHeader(alternate);
        var pinned = Path.Combine(Models, "z-pinned.gguf");
        if (damagedFileExists) File.WriteAllText(pinned, "incomplete");
        File.WriteAllText(Path.Combine(Models, ".corporate-default-model"), "z-pinned.gguf");

        var notReady = CorporateOfflineReadiness.Inspect(_root);
        Assert.False(notReady.ChatModelPresent);
        Assert.Null(notReady.StarterModelName);
        Assert.True(notReady.PinnedChatModelUnavailable);
        Assert.Contains("missing, incomplete, or unreadable", notReady.ToStatusText(false));
        Assert.Contains("mancante, incompleto o illeggibile", notReady.ToStatusText(true));
        Assert.Contains("explicitly choose a local GGUF", notReady.ToStatusText(false));
        Assert.Contains("scegli esplicitamente un GGUF locale", notReady.ToStatusText(true));
        string? fallback = LocalAiPaths.FindBundledCorporateModel(Models);
        Assert.Null(fallback);
        Assert.Equal(alternate, CorporateTextModelChoicePolicy.Resolve(null, alternate, fallback,
            CorporateModelImportPolicy.HasGgufHeader).Path);
        Assert.Equal(alternate, CorporateTextModelChoicePolicy.Resolve(alternate, null, fallback,
            CorporateModelImportPolicy.HasGgufHeader).Path);

        WriteGgufHeader(pinned);
        Assert.Equal(pinned, LocalAiPaths.FindBundledCorporateModel(Models));
        Assert.Equal("z-pinned.gguf", CorporateOfflineReadiness.Inspect(_root).StarterModelName);
    }

    [Fact]
    public void Unpinned_legacy_fallback_skips_incomplete_files_before_considering_viable_local_model()
    {
        Directory.CreateDirectory(Models);
        File.WriteAllText(Path.Combine(Models, "a-incomplete.gguf"), "incomplete");
        var viable = Path.Combine(Models, "z-viable.gguf");
        WriteGgufHeader(viable);

        Assert.Equal(viable, LocalAiPaths.FindBundledCorporateModel(Models));
        Assert.Equal("z-viable.gguf", CorporateOfflineReadiness.Inspect(_root).StarterModelName);
    }

    private static void WriteGgufHeader(string path)
    {
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write);
        file.SetLength(70_000);
        file.Write("GGUF"u8);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
