using System.Text;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ExtraStoreDiscoveryTests
{
    private sealed class FakeRegistry : IStoreRegistry
    {
        public readonly Dictionary<string, List<string>> Keys = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<(string Path, string Name), string> Values = new();

        public FakeRegistry Add(string parent, string child, params (string Name, string Value)[] values)
        {
            if (!Keys.TryGetValue(parent, out var list)) Keys[parent] = list = new List<string>();
            list.Add(child);
            foreach (var (n, v) in values) Values[(parent + "\\" + child, n)] = v;
            return this;
        }

        public IReadOnlyList<string> SubKeys(string path) => Keys.TryGetValue(path, out var l) ? l : Array.Empty<string>();
        public string? GetString(string path, string name) => Values.TryGetValue((path, name), out var v) ? v : null;
    }

    private sealed class FakeFiles : IStoreFiles
    {
        public readonly Dictionary<string, string> Text = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Dirs = new(StringComparer.OrdinalIgnoreCase);
        public string? ReadText(string path, int maxBytes) => Text.TryGetValue(path, out var t) && t.Length <= maxBytes ? t : null;
        public bool IsSafeDirectory(string path) => Dirs.Contains(path);
    }

    // These are only keys in FakeFiles, never folders accessed on the host.
    private static string FixturePath(params string[] parts) =>
        Path.Combine(new[] { Path.GetTempPath(), "parux-extra-store-fixture" }.Concat(parts).ToArray());

    [Theory]
    [InlineData("utf8")]
    [InlineData("utf8-bom")]
    [InlineData("utf16-le")]
    [InlineData("utf16-be")]
    [InlineData("utf32-le")]
    public void Local_text_reader_counts_encoded_bytes_and_keeps_bom_decoding(string name)
    {
        string directory = Directory.CreateTempSubdirectory("parux-store-text-").FullName;
        try
        {
            string file = Path.Combine(directory, "settings.txt");
            const string expected = "Giocabilità: café, 東京";
            Encoding encoding = name switch
            {
                "utf8" => new UTF8Encoding(false),
                "utf8-bom" => new UTF8Encoding(true),
                "utf16-le" => Encoding.Unicode,
                "utf16-be" => Encoding.BigEndianUnicode,
                "utf32-le" => Encoding.UTF32,
                _ => throw new ArgumentOutOfRangeException(nameof(name))
            };
            File.WriteAllText(file, expected, encoding);
            int size = checked((int)new FileInfo(file).Length);
            var reader = new WindowsStoreFiles();

            Assert.True(size > expected.Length);
            Assert.Equal(expected, reader.ReadText(file, size));
            Assert.Null(reader.ReadText(file, size - 1));
            Assert.Null(reader.ReadText(file, 0));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void Local_text_reader_returns_empty_only_for_an_existing_empty_file_with_a_valid_budget()
    {
        string directory = Directory.CreateTempSubdirectory("parux-store-empty-").FullName;
        try
        {
            string file = Path.Combine(directory, "empty.txt");
            File.WriteAllBytes(file, []);
            var reader = new WindowsStoreFiles();
            Assert.Equal(string.Empty, reader.ReadText(file, 0));
            Assert.Null(reader.ReadText(file, -1));
            Assert.Null(reader.ReadText(Path.Combine(directory, "missing.txt"), 8));
            Assert.Null(reader.ReadText(directory, 8));
            Assert.Null(reader.ReadText("relative.txt", 8));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class NoWindowsRegistryFactAttribute : FactAttribute
    {
        public NoWindowsRegistryFactAttribute()
        {
            if (OperatingSystem.IsWindows()) Skip = "Checks the fallback without touching a native registry.";
        }
    }

    [NoWindowsRegistryFact]
    public void Registry_adapter_refuses_native_registry_access_when_unavailable()
    {
        var registry = new WindowsStoreRegistry();
        Assert.Empty(registry.SubKeys("PaRuX fixture"));
        Assert.Null(registry.GetString("PaRuX fixture", "unused"));
    }

    // ---- EA app ----

    private const string EaRoot = @"SOFTWARE\EA Games";

    [Fact]
    public void Ea_reads_install_dir_and_offer_id_from_installerdata()
    {
        string install = FixturePath("EA", "Test Racer");
        var reg = new FakeRegistry().Add(EaRoot, "Test Racer", ("Install Dir", install));
        var files = new FakeFiles();
        files.Dirs.Add(install);
        files.Text[Path.Combine(install, "__Installer", "installerdata.xml")] =
            "<game><contentIDs><contentID>Origin.OFR.50.0001234</contentID></contentIDs></game>";

        var game = Assert.Single(new EaAppGameDiscoveryProvider(reg, files).Discover(CancellationToken.None));

        Assert.Equal("ea", game.ProviderId);
        Assert.Equal("Origin.OFR.50.0001234", game.ProviderGameId);
        Assert.Equal("Test Racer", game.Name);
        Assert.Equal(GameInstallStates.Installed, game.InstallState);
    }

    [Fact]
    public void Ea_without_offer_id_is_listed_but_not_launchable()
    {
        var reg = new FakeRegistry().Add(EaRoot, "Old Game", ("InstallDir", @"C:\G\Old"));
        var files = new FakeFiles();
        files.Dirs.Add(@"C:\G\Old");
        var provider = new EaAppGameDiscoveryProvider(reg, files);

        var game = Assert.Single(provider.Discover(CancellationToken.None));

        Assert.False(provider.TryBuildLaunchUri(game, out _));
        Assert.False(GameStoreLaunchIdPolicy.SupportsOfficialLaunch("ea", game.ProviderGameId));
    }

    [Fact]
    public void Ea_launch_uri_is_the_official_protocol_with_an_escaped_offer_id()
    {
        var provider = new EaAppGameDiscoveryProvider(new FakeRegistry(), new FakeFiles());
        Assert.True(provider.TryBuildLaunchUri(new DiscoveredGameDto("ea", "OFB-EAST:109552316", "x", @"C:\x"), out string uri));
        Assert.Equal("origin2://game/launch/?offerIds=OFB-EAST%3A109552316", uri);
        Assert.False(provider.TryBuildLaunchUri(new DiscoveredGameDto("ea", "x&cmd=calc", "x", @"C:\x"), out _));
    }

    [Fact]
    public void Ea_installerdata_with_dtd_or_garbage_is_ignored()
    {
        Assert.Null(EaAppGameDiscoveryProvider.OfferIdFromInstallerData("<!DOCTYPE a [<!ENTITY x SYSTEM \"file:///c:/x\">]><a>&x;</a>"));
        Assert.Null(EaAppGameDiscoveryProvider.OfferIdFromInstallerData("not xml"));
        Assert.Null(EaAppGameDiscoveryProvider.OfferIdFromInstallerData("<game><contentID>../../evil</contentID></game>"));
    }

    // ---- Battle.net ----

    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    [Fact]
    public void BattleNet_reads_product_code_from_the_blizzard_uninstaller_command()
    {
        var reg = new FakeRegistry()
            .Add(Uninstall, "Game A",
                ("UninstallString", "\"C:\\ProgramData\\Battle.net\\Agent\\Blizzard Uninstaller.exe\" --lang=enUS --uid=wow --displayname=\"Game A\""),
                ("InstallLocation", @"C:\Games\Blizzard\A"), ("DisplayName", "Game A"))
            .Add(Uninstall, "Other App",
                ("UninstallString", "\"C:\\Tools\\unins000.exe\" --uid=wow"),
                ("InstallLocation", @"C:\Tools"), ("DisplayName", "Other App"))
            .Add(Uninstall, "No Location",
                ("UninstallString", "\"C:\\x\\Blizzard Uninstaller.exe\" --uid=d3"), ("DisplayName", "No Location"));
        var files = new FakeFiles();
        files.Dirs.Add(@"C:\Games\Blizzard\A");
        files.Dirs.Add(@"C:\Tools");
        var provider = new BattleNetGameDiscoveryProvider(reg, files);

        var game = Assert.Single(provider.Discover(CancellationToken.None));

        Assert.Equal("wow", game.ProviderGameId);
        Assert.True(provider.TryBuildLaunchUri(game, out string uri));
        Assert.Equal("battlenet://wow", uri);
    }

    [Theory]
    [InlineData("wow", true)]
    [InlineData("hs_beta", true)]
    [InlineData("WoW", false)]
    [InlineData("w", false)]
    [InlineData("wow/../x", false)]
    [InlineData("wow --exec=calc", false)]
    public void BattleNet_codes_are_strictly_validated(string code, bool expected) =>
        Assert.Equal(expected, GameStoreLaunchIdPolicy.BattleNet(code));

    // ---- Ubisoft Connect ----

    private const string Installs = @"SOFTWARE\Ubisoft\Launcher\Installs";

    [Fact]
    public void Ubisoft_lists_numeric_installs_named_after_their_folder_and_builds_uplay_uri()
    {
        string install = FixturePath("Ubisoft", "Test Quest") + Path.DirectorySeparatorChar;
        var reg = new FakeRegistry()
            .Add(Installs, "720", ("InstallDir", install))
            .Add(Installs, "not-numeric", ("InstallDir", FixturePath("Bad")))
            .Add(Installs, "721", ("InstallDir", FixturePath("Missing")));
        var files = new FakeFiles();
        files.Dirs.Add(install);
        var provider = new UbisoftConnectGameDiscoveryProvider(reg, files);

        var game = Assert.Single(provider.Discover(CancellationToken.None));

        Assert.Equal("720", game.ProviderGameId);
        Assert.Equal("Test Quest", game.Name);
        Assert.True(provider.TryBuildLaunchUri(game, out string uri));
        Assert.Equal("uplay://launch/720/0", uri);
        Assert.False(provider.TryBuildLaunchUri(game with { ProviderGameId = "720/../1" }, out _));
    }

    // ---- Xbox / Microsoft Store ----

    private const string Packages = @"SOFTWARE\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
    private const string Manifest =
        "<Package xmlns=\"http://schemas.microsoft.com/appx/manifest/foundation/windows10\">" +
        "<Identity Name=\"Contoso.TestAdventure\" Publisher=\"CN=Contoso\" Version=\"1.0.0.0\"/>" +
        "<Properties><DisplayName>ms-resource:AppName</DisplayName></Properties>" +
        "<Applications><Application Id=\"Game\" Executable=\"game.exe\"/></Applications></Package>";

    [Fact]
    public void Xbox_lists_packages_with_game_config_and_uses_the_shell_appsfolder_moniker()
    {
        // A custom library path: portable coverage should use the MicrosoftGame.Config
        // signal, not simulate the separate Windows XboxGames folder-name heuristic.
        string root = FixturePath("Custom Game Library", "Test Adventure", "Content");
        string ordinaryStoreApp = FixturePath("WindowsApps", "Some.StoreApp");
        var reg = new FakeRegistry()
            .Add(Packages, "Contoso.TestAdventure_1.0.0.0_x64__abcdefghijklm", ("PackageRootFolder", root))
            .Add(Packages, "Some.StoreApp_1.0.0.0_x64__abcdefghijklm", ("PackageRootFolder", ordinaryStoreApp))
            .Add(Packages, "Broken_name", ("PackageRootFolder", root));
        var files = new FakeFiles();
        files.Dirs.Add(root);
        files.Dirs.Add(ordinaryStoreApp);
        files.Text[Path.Combine(root, "AppxManifest.xml")] = Manifest;
        files.Text[Path.Combine(ordinaryStoreApp, "AppxManifest.xml")] = Manifest;
        files.Text[Path.Combine(root, "MicrosoftGame.Config")] =
            "<Game><ShellVisuals DefaultDisplayName=\"Test Adventure\"/></Game>";
        var provider = new XboxGameDiscoveryProvider(reg, files);

        var game = Assert.Single(provider.Discover(CancellationToken.None));

        Assert.Equal("Contoso.TestAdventure_abcdefghijklm!Game", game.ProviderGameId);
        Assert.Equal("Test Adventure", game.Name);
        Assert.True(provider.TryBuildLaunchUri(game, out string uri));
        Assert.Equal(@"shell:AppsFolder\Contoso.TestAdventure_abcdefghijklm!Game", uri);
    }

    [Fact]
    public void Xbox_game_config_without_a_manifest_has_no_verified_activation_id()
    {
        string root = FixturePath("Custom Game Library", "Missing Manifest", "Content");
        var reg = new FakeRegistry().Add(Packages, "Contoso.Fb_1.0.0.0_x64__abcdefghijklm", ("PackageRootFolder", root));
        var files = new FakeFiles();
        files.Dirs.Add(root);
        files.Text[Path.Combine(root, "MicrosoftGame.Config")] =
            "<Game><ShellVisuals DefaultDisplayName=\"Missing Manifest\"/></Game>";
        Assert.Empty(new XboxGameDiscoveryProvider(reg, files).Discover(CancellationToken.None));
    }

    [WindowsFact("The XboxGames fallback requires real Windows path and separator semantics; the registry and store files remain fake.")]
    public void Xbox_without_readable_manifest_is_not_listed_and_name_falls_back_to_the_folder()
    {
        string root = @"D:\XboxGames\Fallback Name\Content";
        var reg = new FakeRegistry().Add(Packages, "Contoso.Fb_1.0.0.0_x64__abcdefghijklm", ("PackageRootFolder", root));
        var files = new FakeFiles();
        files.Dirs.Add(root);
        Assert.Empty(new XboxGameDiscoveryProvider(reg, files).Discover(CancellationToken.None));

        files.Text[root + @"\AppxManifest.xml"] = Manifest;
        Assert.Equal("Fallback Name", Assert.Single(new XboxGameDiscoveryProvider(reg, files).Discover(CancellationToken.None)).Name);
    }

    [Theory]
    [InlineData("Contoso.TestAdventure_1.0.0.0_x64__abcdefghijklm", "Contoso.TestAdventure_abcdefghijklm")]
    [InlineData("Bad_1.0.0.0_x64__short", null)]
    [InlineData("nounderscores", null)]
    public void Xbox_family_name_is_derived_from_the_package_full_name(string full, string? expected) =>
        Assert.Equal(expected, XboxGameDiscoveryProvider.FamilyName(full));

    [Theory]
    [InlineData("Contoso.TestAdventure_abcdefghijklm!Game", true)]
    [InlineData("Contoso.TestAdventure_abcdefghijklm!Game --evil", false)]
    [InlineData(@"..\x_abcdefghijklm!Game", false)]
    [InlineData("Contoso_short!Game", false)]
    public void Xbox_activation_ids_are_strictly_validated(string id, bool expected) =>
        Assert.Equal(expected, GameStoreLaunchIdPolicy.Xbox(id));

    // ---- shared behaviour ----

    [Fact]
    public void Entries_with_unsafe_or_missing_install_directories_are_dropped()
    {
        var reg = new FakeRegistry().Add(Installs, "5", ("InstallDir", @"\\server\share\Game"));
        var files = new FakeFiles(); // nothing registered as a safe directory
        Assert.Empty(new UbisoftConnectGameDiscoveryProvider(reg, files).Discover(CancellationToken.None));
    }

    [Fact]
    public async Task Cancellation_is_honoured()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new UbisoftConnectGameDiscoveryProvider(new FakeRegistry(), new FakeFiles()).DiscoverAsync(cts.Token));
    }

    [Fact]
    public async Task Catalog_merges_providers_and_one_failure_does_not_hide_the_rest()
    {
        var good = new UbisoftConnectGameDiscoveryProvider(
            new FakeRegistry().Add(Installs, "9", ("InstallDir", @"C:\G\Nine")), new FakeFiles { Dirs = { @"C:\G\Nine" } });
        var catalog = new ExtraStoreCatalog(new IExtraStoreProvider[] { new Throwing(), good });

        var all = await catalog.DiscoverAllAsync(CancellationToken.None);

        Assert.Equal("9", Assert.Single(all).ProviderGameId);
        Assert.Same(good, catalog.Find("UBISOFT"));
        Assert.Null(catalog.Find("steam"));
    }

    private sealed class Throwing : IExtraStoreProvider
    {
        public string Id => "boom";
        public Task<IReadOnlyList<DiscoveredGameDto>> DiscoverAsync(CancellationToken ct) => throw new IOException("denied");
        public bool TryBuildLaunchUri(DiscoveredGameDto game, out string uri) { uri = string.Empty; return false; }
    }

    [Fact]
    public void New_sources_join_the_title_catalogue_after_the_existing_stores()
    {
        var discovered = new[]
        {
            new DiscoveredGameDto("ubisoft", "720", "Shared Name", @"C:\a", GameInstallStates.Installed),
            new DiscoveredGameDto("steam", "10", "Shared Name", @"C:\b", GameInstallStates.Installed),
        };
        var title = Assert.Single(GameTitleCatalog.Build(discovered, Array.Empty<ManualGameDto>(),
            new Dictionary<string, GameTitleState>()));
        Assert.Equal(new[] { "steam", "ubisoft" }, title.Installations.Select(i => i.Source).ToArray());
    }
}
