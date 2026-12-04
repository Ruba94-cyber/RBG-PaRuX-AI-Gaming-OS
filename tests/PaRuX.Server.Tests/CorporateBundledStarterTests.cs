using System.Text;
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

    [Fact]
    public void Corrupt_marker_bytes_do_not_pin_a_different_filename_after_replacement_decoding()
    {
        Directory.CreateDirectory(Models);
        var alternate = Path.Combine(Models, "a-legacy.gguf");
        WriteGgufHeader(alternate);
        WriteGgufHeader(Path.Combine(Models, "z-unicode-\uFFFD.gguf"));
        byte[] corrupt = [.. "z-unicode-"u8, 0xFF, .. ".gguf"u8];
        File.WriteAllBytes(Path.Combine(Models, ".corporate-default-model"), corrupt);

        Assert.Equal(((string?)null, true), CorporateOfflineReadiness.FindChatModelCandidate(Models));
        Assert.True(CorporateOfflineReadiness.Inspect(_root).PinnedChatModelUnavailable);
        Assert.Null(CorporateOfflineReadiness.Inspect(_root).StarterModelName);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("oversized")]
    [InlineData("invalid-name")]
    [InlineData("directory")]
    public void Existing_unusable_marker_requires_explicit_choice_without_disabling_legacy_no_marker(string defect)
    {
        Directory.CreateDirectory(Models);
        var alternate = Path.Combine(Models, "local.gguf");
        WriteGgufHeader(alternate);
        string marker = Path.Combine(Models, ".corporate-default-model");
        if (defect == "directory") Directory.CreateDirectory(marker);
        else File.WriteAllText(marker, defect switch
        {
            "oversized" => new string('x', 4097),
            "invalid-name" => "not-a-model.txt",
            _ => string.Empty
        });

        Assert.Equal(((string?)null, true), CorporateOfflineReadiness.FindChatModelCandidate(Models));
        var readiness = CorporateOfflineReadiness.Inspect(_root);
        Assert.True(readiness.PinnedChatModelUnavailable);
        Assert.False(readiness.ChatModelPresent);
        Assert.Null(LocalAiPaths.FindBundledCorporateModel(Models));

        if (defect == "directory") Directory.Delete(marker);
        else File.Delete(marker);
        Assert.Equal((alternate, false), CorporateOfflineReadiness.FindChatModelCandidate(Models));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Supported_marker_encodings_preserve_valid_unicode_names(int format)
    {
        Directory.CreateDirectory(Models);
        WriteGgufHeader(Path.Combine(Models, "a-legacy.gguf"));
        const string model = "z-unicode-\uFFFD.gguf";
        var pinned = Path.Combine(Models, model);
        WriteGgufHeader(pinned);
        Encoding encoding = format switch
        {
            0 => new UTF8Encoding(false),
            1 => new UTF8Encoding(true),
            2 => new UnicodeEncoding(false, true),
            3 => new UnicodeEncoding(true, true),
            4 => new UTF32Encoding(false, true),
            5 => new UTF32Encoding(true, true),
            _ => throw new ArgumentOutOfRangeException(nameof(format)),
        };
        File.WriteAllBytes(Path.Combine(Models, ".corporate-default-model"),
            [.. encoding.GetPreamble(), .. encoding.GetBytes(model + "\r\n")]);

        Assert.Equal((pinned, false), CorporateOfflineReadiness.FindChatModelCandidate(Models));
        Assert.Equal(model, CorporateOfflineReadiness.Inspect(_root).StarterModelName);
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
