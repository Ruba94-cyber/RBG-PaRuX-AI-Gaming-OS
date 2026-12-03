using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameDownloadPortableAdmissionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-portable-admission-").FullName;

    [Theory]
    [InlineData("installer-not-configured")]
    [InlineData("independent-sha-absent")]
    [InlineData("non-zip-package")]
    [InlineData("entrypoint-absent")]
    [InlineData("entrypoint-not-executable")]
    [InlineData("title-blank")]
    [InlineData("title-too-long")]
    [InlineData("title-has-line-break")]
    public async Task Auto_deploy_rejects_each_incomplete_or_invalid_review_before_queue_or_io(string condition)
    {
        var request = Review();
        request = condition switch
        {
            "installer-not-configured" => request,
            "independent-sha-absent" => request with { ExpectedSha256 = null },
            "non-zip-package" => request with { FileName = "demo.7z" },
            "entrypoint-absent" => request with { PortableExecutableRelativePath = null },
            "entrypoint-not-executable" => request with { PortableExecutableRelativePath = "bin/README.txt" },
            "title-blank" => request with { PortableGameTitle = "   " },
            "title-too-long" => request with { PortableGameTitle = new string('G', 201) },
            "title-has-line-break" => request with { PortableGameTitle = "Demo\nGame" },
            _ => throw new ArgumentOutOfRangeException(nameof(condition))
        };
        await RefusedWithoutActivity(request, "Auto-deploy requires a ZIP", condition != "installer-not-configured");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Leftover_portable_fields_never_create_a_job_without_opt_in(bool titleOnly)
    {
        GameDownloadRequest request = Review() with
        {
            AutoInstallPortable = false,
            PortableGameTitle = titleOnly ? "Fixture game" : null,
            PortableExecutableRelativePath = titleOnly ? null : "bin/Fixture.exe"
        };
        await RefusedWithoutActivity(request, "require explicit AutoInstallPortable opt-in", configureInstaller: true);
    }

    private GameDownloadRequest Review() =>
        new("https://fixture.invalid/demo.zip", _root,
            FileName: "demo.zip", ExpectedSha256: new string('a', 64), AutoInstallPortable: true,
            PortableExecutableRelativePath: "bin/Fixture.exe", PortableGameTitle: "Fixture game");

    private async Task RefusedWithoutActivity(GameDownloadRequest request, string reason, bool configureInstaller)
    {
        var library = new ManualGameLibrary(Path.Combine(_root, "manual-games.json"));
        var installer = configureInstaller
            ? new PortableGameInstallService(library, () => false, () => CancellationToken.None,
                Path.Combine(_root, "installed"))
            : null;
        string unchanged = Path.Combine(_root, "notes.txt");
        File.WriteAllText(unchanged, "unrelated fixture");
        string[] initialEntries = Directory.GetFileSystemEntries(_root).Order(StringComparer.Ordinal).ToArray();
        using var recording = new NoRequests();
        using var client = new HttpClient(recording);
        using var manager = new GameDownloadManager(client, () => false, _ => long.MaxValue,
            historyPath: null, retryDelays: [], portableInstaller: installer);

        var refusal = Assert.Throws<GameDownloadException>(() => manager.Enqueue(request));
        Assert.Contains(reason, refusal.Message, StringComparison.Ordinal);
        Assert.True(await manager.WhenIdleAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(manager.List());
        Assert.Empty(library.List());
        Assert.Equal(0, recording.Attempts);
        Assert.Equal(initialEntries, Directory.GetFileSystemEntries(_root).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("unrelated fixture", File.ReadAllText(unchanged));
    }

    private sealed class NoRequests : HttpMessageHandler
    {
        private int _attempts;
        public int Attempts => Volatile.Read(ref _attempts);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _attempts);
            throw new InvalidOperationException("Admission must not dispatch HTTP.");
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
