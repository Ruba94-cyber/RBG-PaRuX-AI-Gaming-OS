using System.IO.Compression;
using System.Text;
using PaRuX.Server.Orchestration.Gaming.Playnite;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteThemeArchiveBoundedTests : IDisposable
{
    private const string Folder = "Aniki_ReMake_bb8728bd-ac83-4324-88b1-ee5c586527d1";
    private const string FixtureYaml = "Mode: Fullscreen\nId: " + Folder
        + "\nName: \"Aniki ReMake fixture\"\nVersion: '3.6.0'\n";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-theme-archive-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Valid_inert_package_extracts_the_exact_manifest_assets_and_license()
    {
        const string yaml = FixtureYaml + "Preview:\n  Name: Layout preview\n  Mode: Preview\n";
        byte[] manifest = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(yaml)).ToArray();
        string package = WritePackage(manifest);
        string stage = Path.Combine(_root, "staging");

        var (info, error) = await PlayniteThemeArchive.ExtractAsync(package, stage, CancellationToken.None);
        Assert.Null(error);
        Assert.NotNull(info);
        Assert.Equal(Folder, info.Id);
        Assert.Equal("Aniki ReMake fixture", info.Name);
        Assert.Equal("3.6.0", info.Version);
        Assert.Equal("LICENSE.txt", info.LicenseFile);
        Assert.Equal(manifest, File.ReadAllBytes(Path.Combine(stage, "theme.yaml")));
        Assert.Equal("fixture", File.ReadAllText(Path.Combine(stage, "Views", "Readme.txt")));
    }

    [Fact]
    public async Task Honest_manifest_exactly_at_the_declared_limit_is_accepted()
    {
        int cap = PlayniteThemeArchive.MaxManifestBytes;
        string text = FixtureYaml + "#" + new string('x', cap - FixtureYaml.Length - 1);
        string package = WritePackage(Encoding.UTF8.GetBytes(text));
        using ZipArchive zip = ZipFile.OpenRead(package);
        Assert.Equal(cap, zip.GetEntry("theme.yaml")!.Length);
        var (info, error) = await PlayniteThemeArchive.ValidateAsync(zip, CancellationToken.None);
        Assert.NotNull(info);
        Assert.Null(error);
    }

    [Fact]
    public async Task Ordinary_package_with_manifest_one_byte_over_declared_cap_is_refused_before_staging()
    {
        int cap = PlayniteThemeArchive.MaxManifestBytes;
        string text = FixtureYaml + "#" + new string('x', cap - FixtureYaml.Length);
        string package = WritePackage(Encoding.UTF8.GetBytes(text));
        string stage = Path.Combine(_root, "staging");
        using (ZipArchive zip = ZipFile.OpenRead(package))
            Assert.Equal(cap + 1, zip.GetEntry("theme.yaml")!.Length);

        var (info, error) = await PlayniteThemeArchive.ExtractAsync(package, stage, CancellationToken.None);
        Assert.Null(info);
        Assert.Contains("unexpectedly large", error);
        Assert.False(Directory.Exists(stage));
    }

    [Fact]
    public async Task Manifest_stream_without_preknown_length_reads_no_more_than_the_limit_plus_one()
    {
        int cap = PlayniteThemeArchive.MaxManifestBytes;
        using var source = new ProbeStream(new byte[cap + 128]);
        Assert.Null(await PlayniteThemeArchive.ReadManifestAsync(source, CancellationToken.None));
        Assert.Equal(cap + 1, source.BytesRead);
    }

    [Fact]
    public async Task Duplicate_or_nested_identity_does_not_satisfy_the_top_level_manifest()
    {
        foreach (string yaml in new[]
        {
            FixtureYaml + "Name: Aniki ReMake second display title\n",
            "Mode: Fullscreen\nId: " + Folder + "\nPreview:\n  Name: Aniki ReMake display title\n"
        })
        {
            string package = WritePackage(Encoding.UTF8.GetBytes(yaml));
            using ZipArchive zip = ZipFile.OpenRead(package);
            var (info, error) = await PlayniteThemeArchive.ValidateAsync(zip, CancellationToken.None);
            Assert.Null(info);
            Assert.Contains("could not be read", error);
        }
    }

    [Fact]
    public async Task Stop_before_validation_opens_no_package_or_staging_directory()
    {
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        string stage = Path.Combine(_root, "staging");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PlayniteThemeArchive.ExtractAsync(
            Path.Combine(_root, "missing.pthm"), stage, stopped.Token));
        Assert.False(Directory.Exists(stage));
    }

    [Fact]
    public async Task Stop_during_bounded_manifest_read_is_not_returned_as_valid_metadata()
    {
        using var stopped = new CancellationTokenSource();
        using var source = new ProbeStream(Encoding.UTF8.GetBytes(FixtureYaml), onRead: stopped.Cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PlayniteThemeArchive.ReadManifestAsync(source, stopped.Token));
        Assert.Equal(1, source.ReadCalls);
        Assert.Equal(stopped.Token, source.LastReadToken);
    }

    [Fact]
    public async Task Stop_during_asset_read_is_checked_before_writing_that_chunk()
    {
        using var stopped = new CancellationTokenSource();
        using var source = new ProbeStream(new byte[32], onRead: stopped.Cancel);
        using var destination = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PlayniteThemeArchive.CopyEntryAsync(
            source, destination, new byte[8], 32, 32, stopped.Token));
        Assert.Equal(1, source.ReadCalls);
        Assert.Equal(stopped.Token, source.LastReadToken);
        Assert.Equal(0, destination.Length);
    }

    private string WritePackage(byte[] manifest)
    {
        Directory.CreateDirectory(_root);
        string path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".pthm");
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Add("theme.yaml", manifest);
        Add("LICENSE.txt", Encoding.UTF8.GetBytes("Fixture license text"));
        Add("Views/Readme.txt", Encoding.UTF8.GetBytes("fixture"));
        return path;

        void Add(string name, byte[] bytes)
        {
            using Stream entry = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
            entry.Write(bytes);
        }
    }

    private sealed class ProbeStream(byte[] bytes, Action? onRead = null) : MemoryStream(bytes)
    {
        internal int ReadCalls { get; private set; }
        internal int BytesRead { get; private set; }
        internal CancellationToken LastReadToken { get; private set; }
        public override long Length => throw new InvalidOperationException("The validation must not trust stream length.");
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            LastReadToken = cancellationToken;
            int read = Read(buffer.Span);
            BytesRead += read;
            onRead?.Invoke(); // Intentionally finish the inert read even if STOP landed while waiting.
            return ValueTask.FromResult(read);
        }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
