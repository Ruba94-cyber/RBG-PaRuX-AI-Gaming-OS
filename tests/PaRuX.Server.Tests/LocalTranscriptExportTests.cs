using System.Reflection;
using System.Text;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalTranscriptExportTests
{
    [Fact]
    public async Task Exact_unicode_transcript_becomes_a_new_plain_text_file()
    {
        using TempFolder temp = new();
        const string text = "Prima riga: perché?\r\nUne deuxième ligne.\n空と森 🌱";
        string? saved = await Save(temp.Path, text, () => true);
        Assert.NotNull(saved);
        Assert.Equal(temp.Path, Path.GetDirectoryName(saved));
        Assert.EndsWith(".txt", saved, StringComparison.Ordinal);
        Assert.Equal(Encoding.UTF8.GetBytes(text), await File.ReadAllBytesAsync(saved));
        Assert.Equal(new[] { saved }, Directory.GetFiles(temp.Path));
        string? second = await Save(temp.Path, text + "!", () => true);
        Assert.NotEqual(saved, second);
        Assert.Equal(text, await File.ReadAllTextAsync(saved));
    }

    [Fact]
    public async Task A_retired_selection_after_the_write_is_not_published()
    {
        using TempFolder temp = new();
        int checks = 0;
        bool IsCurrent() => ++checks < 3;
        Assert.Null(await Save(temp.Path, "Original sample transcript.", IsCurrent));
        Assert.Equal(3, checks);
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public async Task A_destination_appearing_before_publication_is_never_overwritten()
    {
        using TempFolder temp = new();
        int checks = 0;
        string? competing = null;
        bool IsCurrent()
        {
            if (++checks == 3)
            {
                string staged = Assert.Single(Directory.GetFiles(temp.Path, "*.partial"));
                competing = Path.ChangeExtension(staged, ".txt");
                File.WriteAllText(competing, "independent existing file");
            }
            return true;
        }
        await Assert.ThrowsAsync<IOException>(() => Save(temp.Path, "do not overwrite", IsCurrent));
        Assert.NotNull(competing);
        Assert.Equal("independent existing file", await File.ReadAllTextAsync(competing));
        Assert.Equal(new[] { competing }, Directory.GetFiles(temp.Path));
    }

    [Fact]
    public async Task Pre_retired_and_blank_requests_never_create_any_copy()
    {
        using TempFolder temp = new();
        Assert.Null(await Save(temp.Path, "not current", () => false));
        Assert.Null(await Save(temp.Path, " \r\n ", () => true));
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public async Task Utf8_budget_and_malformed_unicode_refuse_before_any_write()
    {
        using TempFolder temp = new();
        await Assert.ThrowsAsync<InvalidDataException>(() => Save(temp.Path, new string('圭', 1_400_000), () => true));
        await Assert.ThrowsAsync<EncoderFallbackException>(() => Save(temp.Path, "\ud800", () => true));
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public void Only_explicit_export_uses_the_exact_visible_transcript_after_folder_selection()
    {
        const string relative = "src/PaRuX.App/Views/CreateWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("_saveTranscript.Click += async (_, _) => await ExportTranscriptAsync()", view);
        int start = view.IndexOf("private async Task ExportTranscriptAsync()", StringComparison.Ordinal);
        int end = view.IndexOf("private async Task TranscribeAsync()", start, StringComparison.Ordinal);
        string export = view[start..end];
        Assert.Contains("_sttExportRequest == request && _sttSelection == selection", export);
        Assert.Contains("string.Equals(_transcription.Text, text, StringComparison.Ordinal)", export);
        Assert.Contains("if (directory is null || !OwnsSelection()) return;", export);
        Assert.Contains("InspectDirectoryChain(directory) == DirectoryObservation.Ordinary", export);
        Assert.DoesNotContain("SpeechClient", export);
        Assert.DoesNotContain("FileIO.WriteTextAsync", export);
        Assert.DoesNotContain("Clipboard", export);
    }

    private static Task<string?> Save(string dir, string text, Func<bool> current)
    {
        MethodInfo? method = typeof(LocalTranscriptExportTests).Assembly.GetType("PaRuX.Services.LocalTranscriptExport")
            ?.GetMethod("SaveCopyAsync", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return (Task<string?>)method.Invoke(null, [dir, text, current])!;
    }

    private sealed class TempFolder : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("parux-transcript-export-fixture-");
        internal string Path => _dir.FullName;
        public void Dispose() => _dir.Delete(recursive: true);
    }
}
