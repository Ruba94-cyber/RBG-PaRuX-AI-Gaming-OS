using System.IO.Compression;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchivePortableNameConsistencyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Case_only_file_duplicate_keeps_first_preview_text_with_the_same_result_on_any_host(bool lenient)
    {
        using var profile = new TemporaryPath();
        string archivePath = Path.Combine(profile.Root, "pages.zip");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            Write(archive, "notes/Page.txt", "first page");
            Write(archive, "notes/page.txt", "second page");
            Write(archive, "notes/follow-up.txt", "follow up");
        }

        string destination = Path.Combine(profile.Root, "expanded");
        List<string>? diagnostics = lenient ? [] : null;
        Task Extract() => SafeArchiveExtractor.ExtractAsync(
            archivePath, destination, CancellationToken.None, skippedEntries: diagnostics);

        if (diagnostics is null)
            Assert.Equal("Archive contains a duplicate file name.", (await Assert.ThrowsAsync<IOException>(Extract)).Message);
        else
        {
            await Extract();
            Assert.Equal("notes/page.txt (duplicate or case-colliding name)", Assert.Single(diagnostics));
            Assert.Equal("follow up", File.ReadAllText(Path.Combine(destination, "notes", "follow-up.txt")));
        }

        string notes = Path.Combine(destination, "notes");
        string first = Assert.Single(Directory.EnumerateFiles(notes),
            path => Path.GetFileName(path).Equals("page.txt", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Page.txt", Path.GetFileName(first));
        Assert.Equal("first page", File.ReadAllText(first));
        Assert.Empty(Directory.EnumerateFiles(notes, ".parux-extract-*.tmp"));
    }

    private static void Write(ZipArchive archive, string name, string text)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write(text);
    }

    private sealed class TemporaryPath : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("parux-portable-names-").FullName;
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
