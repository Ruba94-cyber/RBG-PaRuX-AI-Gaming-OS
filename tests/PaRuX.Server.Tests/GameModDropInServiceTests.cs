using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Pure inert files in isolated temp folders. This tests a ZIP-compatible
/// opt-in drop-in *adapter*, not that any particular game accepts the archive.
/// No game, mod loader, executable, GPU, network or installer is launched.
/// </summary>
public sealed class GameModDropInServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "parux-mod-dropin-" + Guid.NewGuid().ToString("N"));
    private string Exports => Path.Combine(_root, "exported");
    private string Receipts => Path.Combine(_root, "receipts");
    private string Mods => Path.Combine(_root, "Synthetic Offline RPG", "mods");
    private string GameExe => Path.Combine(_root, "Synthetic Offline RPG", "SyntheticGame.exe");
    private bool _gaming;
    private bool _gameRunning;

    public GameModDropInServiceTests()
    {
        Directory.CreateDirectory(Exports);
        Directory.CreateDirectory(Receipts);
        Directory.CreateDirectory(Mods);
        File.WriteAllText(GameExe, "inert EXE fixture; never run");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData("ready")]
    [InlineData("no-backup")]
    [InlineData("changed-archive")]
    [InlineData("changed-live")]
    [InlineData("wrong-review")]
    [InlineData("pending-archive")]
    [InlineData("pending-restore")]
    [InlineData("game-running")]
    [InlineData("gaming")]
    public void Detach_preview_only_reports_verified_exact_pairs_and_never_mutates(string state)
    {
        var service = Service();
        var bundle = WriteBundle();
        var installed = service.Install(Request(bundle.Path, bundle.Sha));
        if (state != "no-backup") service.StageDisable(ArchiveRequest(installed));
        string archive = Path.Combine(Receipts, "parux-mod-" + installed.Id + ".inactive-backup");
        static void MutateSameLength(string path)
        {
            byte[] file = File.ReadAllBytes(path);
            file[^1] ^= 0x01;
            File.WriteAllBytes(path, file);
        }
        if (state == "changed-archive") MutateSameLength(archive);
        if (state == "changed-live") MutateSameLength(installed.InstalledFile);
        if (state == "pending-archive") File.Copy(archive, archive + ".partial");
        if (state == "pending-restore")
            File.Copy(archive, Path.Combine(Mods, ".parux-mod-" + installed.Id + ".restore.partial"));
        File.WriteAllText(Path.Combine(Mods, "unrelated.txt"), "unrelated fixture");
        _gameRunning = state == "game-running";
        _gaming = state == "gaming";
        var request = new GameModDropInDetachPreviewRequest(installed.Id,
            state == "wrong-review" ? new string('0', 64) : installed.InstalledSha256);
        string[] Snapshot() => Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Order()
            .Select(path => path + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();
        var before = Snapshot();
        if (state == "ready")
            Assert.Equal(new(installed.Id, installed.InstalledSha256, "verified-pair") { ReverseDependencyState = "clear" }, service.PreviewDetach(request));
        else
            Assert.Throws<InvalidOperationException>(() => service.PreviewDetach(request));
        Assert.Equal(before, Snapshot());
    }

    [Theory]
    [InlineData("desktop", HttpStatusCode.OK)]
    [InlineData("browser", HttpStatusCode.Forbidden)]
    [InlineData("paired", HttpStatusCode.Forbidden)]
    public async Task Detach_preview_route_is_owner_only_and_does_not_expose_paths(string role, HttpStatusCode expected)
    {
        const string endpoint = "/api/v1/gaming/mods/drop-in/preview-detach";
        var service = Service();
        var bundle = WriteBundle();
        var installed = service.Install(Request(bundle.Path, bundle.Sha));
        service.StageDisable(ArchiveRequest(installed));

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        RegisterDropInFixture(builder, service);
        builder.Services.AddSingleton<GameAssetModService>(_ => throw new InvalidOperationException("Unused fixture"));
        builder.Services.AddSingleton<LocalRuntimeService>(_ => throw new InvalidOperationException("Unused fixture"));
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Items["PaRuXOwner"] = role;
            await next(context);
        });
        app.MapGameAssetModEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync(endpoint,
            new GameModDropInDetachPreviewRequest(installed.Id, installed.InstalledSha256));
        Assert.Equal(expected, response.StatusCode);
        if (expected != HttpStatusCode.OK) return;
        Assert.True(response.Headers.CacheControl?.NoStore);
        var parsed = await response.Content.ReadFromJsonAsync<GameModDropInDetachPreviewDto>();
        Assert.Equal(new(installed.Id, installed.InstalledSha256, "verified-pair") { ReverseDependencyState = "clear" }, parsed);
        Assert.DoesNotContain("inactive-backup", await response.Content.ReadAsStringAsync());
        Assert.True(File.Exists(installed.InstalledFile));
    }

    [Theory]
    [InlineData("installed", "blocked")]
    [InlineData("changed-bytes", "blocked")]
    [InlineData("other-game", "clear")]
    [InlineData("absent", "clear")]
    [InlineData("backup-only", "clear")]
    [InlineData("incorrect-digest", "unknown")]
    [InlineData("incorrect-file", "unknown")]
    [InlineData("unbound", "unknown")]
    [InlineData("corrupt", "unknown")]
    [InlineData("capped", "unknown")]
    [InlineData("blocked-plus-corrupt", "blocked")]
    public void Reverse_dependency_preview_and_legacy_removal_use_the_same_scoped_admission(string scenario, string expected)
    {
        var service = Service();
        var source = WriteBundle();
        var prerequisite = service.Install(Request(source.Path, source.Sha));
        var extra = WriteBundle("textures/helmet.png");
        var dependent = service.Install(Request(extra.Path, extra.Sha) with
        {
            RequiredMods = [new(prerequisite.Id, prerequisite.InstalledSha256)]
        });
        service.StageDisable(ArchiveRequest(prerequisite));
        string backup = Path.Combine(Receipts, "parux-mod-" + prerequisite.Id + ".inactive-backup");
        string dependentReceipt = Path.Combine(Receipts, "parux-mod-" + dependent.Id + ".json");
        var record = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(dependentReceipt))!.AsObject();
        void Update() => File.WriteAllText(dependentReceipt, record.ToJsonString());
        switch (scenario)
        {
            case "changed-bytes":
                File.WriteAllText(dependent.InstalledFile, "edited inert fixture contents");
                break;
            case "other-game":
                string otherGame = Path.Combine(_root, "OtherGame.exe");
                File.WriteAllText(otherGame, "other inert fixture");
                record["GameExecutablePath"] = otherGame;
                Update();
                break;
            case "absent":
                File.Delete(dependent.InstalledFile);
                break;
            case "backup-only":
                service.StageDisable(ArchiveRequest(dependent));
                File.Delete(dependent.InstalledFile); // fixture state; not a PaRuX disable operation
                break;
            case "incorrect-digest":
                record["RequiredMods"]![0]!["InstalledSha256"] = new string('a', 64);
                Update();
                break;
            case "incorrect-file":
                record["InstalledFile"] = Path.Combine(Mods, "not-the-recorded-leaf.zip");
                Update();
                break;
            case "unbound":
                record["GameExecutablePath"] = null;
                Update();
                break;
            case "corrupt":
                File.WriteAllText(dependentReceipt, "interrupted fixture JSON");
                break;
            case "blocked-plus-corrupt":
                File.WriteAllText(Path.Combine(Receipts, "parux-mod-" + Guid.NewGuid().ToString("N") + ".json"),
                    "interrupted unrelated fixture JSON");
                break;
            case "capped":
                // Exercise only the incomplete traversal here. A real blocker can
                // legitimately win if observed before the cap, and directory order
                // is not specified. The blocked-plus-corrupt case covers that priority.
                File.Delete(dependent.InstalledFile);
                for (int i = 0; i < 801; i++)
                    File.WriteAllText(Path.Combine(Receipts, $"owned-fixture-{i}.note"), "fixture");
                break;
        }

        string[] Snapshot() => Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => path + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();
        string[] before = Snapshot();
        var observation = service.PreviewDetach(new(prerequisite.Id, prerequisite.InstalledSha256));
        Assert.Equal("verified-pair", observation.State);
        Assert.Equal(expected, observation.ReverseDependencyState);
        string response = JsonSerializer.Serialize(observation);
        Assert.DoesNotContain(dependent.Id, response, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Mods, response);
        Assert.Equal(before, Snapshot());

        // The legacy Remove path intentionally refuses if this fixture backup is present.
        // Clear our own test backup outside the operation to exercise its dependency admission.
        File.Delete(backup);
        before = Snapshot();
        var request = new GameModDropInRemoveRequest(prerequisite.Id, Consent: true, OfflineGameClosedConfirmed: true);
        if (expected == "clear")
        {
            Assert.True(service.Remove(request));
            Assert.False(File.Exists(prerequisite.InstalledFile));
            Assert.True(File.Exists(dependentReceipt));
        }
        else
        {
            var failure = Assert.Throws<InvalidOperationException>(() => service.Remove(request));
            Assert.Contains(expected == "blocked" ? "requires this mod" : "could not verify", failure.Message);
            Assert.Equal(before, Snapshot());
        }
    }

    private void RegisterDropInFixture(WebApplicationBuilder builder, GameModDropInService service)
    {
        builder.Services.AddSingleton(service);
        // The mapped route set includes owner-only exact game card inventory. Register
        // the actual library over disposable fixture state, as production does.
        builder.Services.AddSingleton(new ManualGameLibrary(Path.Combine(_root, "manual-games.json")));
    }

    private GameModDropInService Service() =>
        new(() => _gaming, Exports, Receipts, _ => _gameRunning);

    // A tiny harmless PNG with a standard IHDR. The adapter only validates
    // dimensions/header and ZIP SHA; raster decoding belongs to generation.
    private static byte[] InertPng()
    {
        byte[] png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Y9/xS8AAAAASUVORK5CYII=");
        return png;
    }

    private (string Path, string Sha) WriteBundle(
        string assetPath = "textures/armor.png", bool extraExecutable = false, bool otherImage = false,
        string title = "Synthetic Offline RPG")
    {
        byte[] image = otherImage ? Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGOQCO0DAAGEAPyWP0sZAAAAAElFTkSuQmCC") : InertPng();
        string path = Path.Combine(Exports, "parux-game-texture-" +
            Guid.NewGuid().ToString("N") + ".zip");
        using (var file = File.Create(path))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        {
            var texture = zip.CreateEntry(assetPath);
            using (Stream dst = texture.Open()) dst.Write(image);
            var manifest = zip.CreateEntry(".parux/manifest.json");
            using (Stream dst = manifest.Open())
            {
                JsonSerializer.Serialize(dst, new
                {
                    formatVersion = 1, createdBy = "PaRuX",
                    kind = "png-overlay", title,
                    relativeAssetPath = assetPath,
                    originalSha256 = new string('a', 64),
                    modifiedSha256 = Convert.ToHexString(SHA256.HashData(image)).ToLowerInvariant(),
                    width = 1, height = 1, changedPixels = 1,
                    installation = "manual", hotReloadGuaranteed = false
                });
            }
            if (extraExecutable)
            {
                using Stream bad = zip.CreateEntry("autorun.exe").Open();
                bad.WriteByte(7);
            }
        }
        string sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))
            .ToLowerInvariant();
        return (path, sha);
    }

    private GameModDropInInstallRequest Request(string path, string sha, bool compatible = true,
        bool closed = true, string? folder = null) =>
        new(path, sha, folder ?? Mods, compatible, closed, GameExe);

    [Fact]
    public void Required_installation_is_verified_persisted_and_cannot_be_removed_first()
    {
        var prerequisiteBundle = WriteBundle();
        var overlay = WriteBundle("textures/overlay.png");
        var required = Service().Install(Request(prerequisiteBundle.Path, prerequisiteBundle.Sha));
        GameModDropInDependency declaration = new(required.Id, required.InstalledSha256);
        var installed = Service().Install(Request(overlay.Path, overlay.Sha) with
        { RequiredMods = [declaration] });
        var restarted = Service();
        Assert.Equal(declaration, Assert.Single(restarted.List().Single(x => x.Id == installed.Id).RequiredMods!));
        Assert.Throws<InvalidOperationException>(() => restarted.Remove(new(required.Id, true, true)));
        Assert.True(File.Exists(required.InstalledFile));
        Assert.True(restarted.Remove(new(installed.Id, true, true)));
        Assert.True(restarted.Remove(new(required.Id, true, true)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Install_requires_the_entire_fresh_chain_before_writing(bool legacyCycle)
    {
        var service = Service();
        var leafBundle = WriteBundle();
        var middleBundle = WriteBundle("textures/chain-middle.png");
        var topBundle = WriteBundle("textures/chain-top.png");
        var leaf = service.Install(Request(leafBundle.Path, leafBundle.Sha));
        var middle = service.Install(Request(middleBundle.Path, middleBundle.Sha) with
        {
            RequiredMods = [new(leaf.Id, leaf.InstalledSha256)]
        });
        var request = Request(topBundle.Path, topBundle.Sha) with
        {
            RequiredMods = [new(middle.Id, middle.InstalledSha256)]
        };
        string leafReceipt = Path.Combine(Receipts, "parux-mod-" + leaf.Id + ".json");
        byte[] originalReceipt = File.ReadAllBytes(leafReceipt);
        byte[] originalZip = File.ReadAllBytes(leaf.InstalledFile);
        if (legacyCycle)
        {
            var metadata = System.Text.Json.Nodes.JsonNode.Parse(originalReceipt)!;
            metadata["RequiredMods"] = JsonSerializer.SerializeToNode(
                new[] { new GameModDropInDependency(middle.Id, middle.InstalledSha256) });
            File.WriteAllText(leafReceipt, metadata.ToJsonString());
        }
        else
            File.Delete(leaf.InstalledFile); // ordinary external removal in disposable fixture

        var before = Directory.GetFiles(_root, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, File.ReadAllBytes);
        Assert.Throws<InvalidOperationException>(() => Service().Install(request));
        Assert.Equal(before.Keys.Order(), Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Order());
        foreach (var (path, bytes) in before) Assert.Equal(bytes, File.ReadAllBytes(path));

        if (legacyCycle) File.WriteAllBytes(leafReceipt, originalReceipt);
        else File.WriteAllBytes(leaf.InstalledFile, originalZip);
        var installed = Service().Install(request);
        Assert.Equal(File.ReadAllBytes(topBundle.Path), File.ReadAllBytes(installed.InstalledFile));
        Assert.Equal(originalZip, File.ReadAllBytes(leaf.InstalledFile));
        Assert.Equal(File.ReadAllBytes(middleBundle.Path), File.ReadAllBytes(middle.InstalledFile));
    }

    [Fact]
    public void Restore_rechecks_persisted_required_ZIP_without_modifying_backup_or_target()
    {
        var prerequisiteBundle = WriteBundle();
        var overlay = WriteBundle("textures/restorable-overlay.png");
        var service = Service();
        var required = service.Install(Request(prerequisiteBundle.Path, prerequisiteBundle.Sha));
        GameModDropInDependency declaration = new(required.Id, required.InstalledSha256);
        var installed = service.Install(Request(overlay.Path, overlay.Sha) with
        { RequiredMods = [declaration] });
        service.StageDisable(ArchiveRequest(installed));
        var backup = Assert.Single(Directory.GetFiles(Receipts, "*.inactive-backup"));
        byte[] backupBytes = File.ReadAllBytes(backup);
        File.Delete(installed.InstalledFile); // isolated external disappearance, not a PaRuX disable
        byte[] requiredBytes = File.ReadAllBytes(required.InstalledFile);
        File.Delete(required.InstalledFile);
        var restarted = Service();

        Assert.Throws<InvalidOperationException>(() => restarted.RestoreBackup(RestoreRequest(installed)));
        Assert.Empty(Directory.GetFiles(Mods));
        Assert.Equal(backupBytes, File.ReadAllBytes(backup));
        File.WriteAllBytes(required.InstalledFile, requiredBytes);
        var restored = restarted.RestoreBackup(RestoreRequest(installed));
        Assert.Equal(declaration, Assert.Single(restored.RequiredMods!));
        Assert.Equal(backupBytes, File.ReadAllBytes(restored.InstalledFile));
    }

    [Fact]
    public void Required_ZIP_changed_during_install_is_rechecked_before_publication()
    {
        var prerequisiteBundle = WriteBundle();
        var overlay = WriteBundle("textures/recheck-overlay.png");
        var required = Service().Install(Request(prerequisiteBundle.Path, prerequisiteBundle.Sha));
        int checks = 0;
        var service = new GameModDropInService(() => false, Exports, Receipts, _ =>
        {
            if (++checks == 2) File.AppendAllText(required.InstalledFile, "externally changed");
            return false;
        });
        var request = Request(overlay.Path, overlay.Sha) with
        { RequiredMods = [new(required.Id, required.InstalledSha256)] };
        Assert.Throws<InvalidOperationException>(() => service.Install(request));
        Assert.Equal(required.InstalledFile, Assert.Single(Directory.GetFiles(Mods)));
        var pending = Assert.Single(Service().List(), receipt => receipt.Id != required.Id);
        Assert.Equal("missing", pending.State);
        Assert.True(Service().Remove(new(pending.Id, true, true)));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("different-hash")]
    [InlineData("changed")]
    [InlineData("missing")]
    [InlineData("different-folder")]
    [InlineData("different-executable")]
    [InlineData("duplicate")]
    [InlineData("unverified-recovery")]
    [InlineData("over-limit")]
    public void Invalid_required_mod_does_not_create_new_ZIP_or_receipt(string condition)
    {
        var prerequisiteBundle = WriteBundle();
        var overlay = WriteBundle("textures/overlay.png");
        var service = Service();
        var required = service.Install(Request(prerequisiteBundle.Path, prerequisiteBundle.Sha));
        var request = Request(overlay.Path, overlay.Sha);
        var declaration = new GameModDropInDependency(required.Id, required.InstalledSha256);
        switch (condition)
        {
            case "unknown": declaration = declaration with { ReceiptId = Guid.NewGuid().ToString("N") }; break;
            case "different-hash": declaration = declaration with { InstalledSha256 = new string('a', 64) }; break;
            case "changed": File.AppendAllText(required.InstalledFile, "externally changed"); break;
            case "missing": File.Delete(required.InstalledFile); break;
            case "unverified-recovery":
                service.StageDisable(ArchiveRequest(required));
                File.WriteAllText(Assert.Single(Directory.GetFiles(Receipts, "*.inactive-backup")), "changed backup");
                break;
            case "different-folder":
                string other = Directory.CreateDirectory(Path.Combine(_root, "other", "mods")).FullName;
                request = request with { TargetModFolder = other };
                break;
            case "different-executable":
                string otherExe = Path.Combine(_root, "otherGame.exe");
                File.WriteAllText(otherExe, "inert fixture");
                request = request with { GameExecutablePath = otherExe };
                break;
        }
        request = request with { RequiredMods = condition == "duplicate" ? [declaration, declaration]
            : condition == "over-limit" ? Enumerable.Range(0, 5).Select(_ => declaration with
            { ReceiptId = Guid.NewGuid().ToString("N") }).ToArray() : [declaration] };
        string[] initial = Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Order().ToArray();
        Exception? failure = Record.Exception(() => service.Install(request));
        if (condition is "duplicate" or "over-limit") Assert.IsType<ArgumentException>(failure);
        else Assert.IsType<InvalidOperationException>(failure);
        Assert.Equal(initial, Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Order().ToArray());
    }

    [Fact]
    public void Installs_only_a_fresh_named_zip_and_removes_after_restart_with_sha_proof()
    {
        var bundle = WriteBundle();
        File.WriteAllText(Path.Combine(Mods, "my-original-mod.zip"), "foreign fixture");
        var service = Service();
        Assert.Empty(service.List());
        GameModDropInReceiptDto item = service.Install(Request(bundle.Path, bundle.Sha));
        Assert.StartsWith(Mods, item.InstalledFile);
        Assert.Equal("installed", item.State);
        Assert.Equal(GameExe, item.GameExecutablePath);
        Assert.EndsWith(".zip", item.InstalledFile);
        Assert.Equal(File.ReadAllBytes(bundle.Path), File.ReadAllBytes(item.InstalledFile));
        Assert.Equal("foreign fixture", File.ReadAllText(Path.Combine(Mods, "my-original-mod.zip")));
        Assert.Single(service.List());

        // A fresh Core instance can still see its durable receipt.
        var restarted = Service();
        Assert.Equal(item.Id, Assert.Single(restarted.List()).Id);
        Assert.True(restarted.Remove(new(item.Id, Consent: true, OfflineGameClosedConfirmed: true)));
        Assert.False(File.Exists(item.InstalledFile));
        Assert.True(File.Exists(bundle.Path)); // owner export isn't deleted
        Assert.Equal("foreign fixture", File.ReadAllText(Path.Combine(Mods, "my-original-mod.zip")));
        Assert.Empty(restarted.List());
    }

    [Fact]
    public void A_running_or_paused_game_blocks_install_and_later_removal_even_with_consent()
    {
        var bundle = WriteBundle();
        _gameRunning = true;
        Assert.Throws<InvalidOperationException>(() =>
            Service().Install(Request(bundle.Path, bundle.Sha)));
        Assert.Empty(Service().List());
        Assert.Empty(Directory.EnumerateFiles(Mods));

        _gameRunning = false;
        var installed = Service().Install(Request(bundle.Path, bundle.Sha));
        _gameRunning = true;
        Assert.Throws<InvalidOperationException>(() =>
            Service().Remove(new(installed.Id, true, true)));
        Assert.True(File.Exists(installed.InstalledFile));
        Assert.Single(Service().List());

        _gameRunning = false;
        Assert.True(Service().Remove(new(installed.Id, true, true)));
        Assert.False(File.Exists(installed.InstalledFile));
    }

    [Fact]
    public void Game_relaunch_between_preflight_and_publish_refuses_ZIP_commit()
    {
        var bundle = WriteBundle();
        int checks = 0;
        var service = new GameModDropInService(() => false, Exports, Receipts,
            _ => ++checks >= 2); // closed during request admission, running before rename
        Assert.Throws<InvalidOperationException>(() =>
            service.Install(Request(bundle.Path, bundle.Sha)));
        Assert.True(checks >= 2);
        Assert.Empty(Directory.EnumerateFiles(Mods));
        // A prewrite crash/relaunch receipt is deliberate, recoverable and
        // does not itself prove a mod was ever installed.
        var pending = Assert.Single(Service().List());
        Assert.Equal("missing", pending.State);
        _gameRunning = false;
        Assert.True(Service().Remove(new(pending.Id, true, true)));
        Assert.Empty(Service().List());
    }

    [Fact]
    public void Game_relaunch_before_remove_commit_keeps_the_original_ZIP_and_receipt()
    {
        var bundle = WriteBundle();
        var installed = Service().Install(Request(bundle.Path, bundle.Sha));
        int checks = 0;
        var service = new GameModDropInService(() => false, Exports, Receipts,
            _ => ++checks >= 2);
        Assert.Throws<InvalidOperationException>(() =>
            service.Remove(new(installed.Id, true, true)));
        Assert.True(checks >= 2);
        Assert.True(File.Exists(installed.InstalledFile));
        Assert.Equal("installed", Assert.Single(Service().List()).State);
    }

    [Fact]
    public void Game_relaunch_at_final_install_gate_leaves_only_a_recoverable_receipt()
    {
        var bundle = WriteBundle();
        int checks = 0;
        var service = new GameModDropInService(() => false, Exports, Receipts,
            _ => ++checks >= 3);
        Assert.Throws<InvalidOperationException>(() =>
            service.Install(Request(bundle.Path, bundle.Sha)));
        Assert.True(checks >= 3);
        Assert.Empty(Directory.EnumerateFiles(Mods));
        Assert.Equal("missing", Assert.Single(Service().List()).State);
    }

    [Fact]
    public void Game_relaunch_at_final_removal_gate_does_not_delete_mod()
    {
        var bundle = WriteBundle();
        var installed = Service().Install(Request(bundle.Path, bundle.Sha));
        int checks = 0;
        var service = new GameModDropInService(() => false, Exports, Receipts,
            _ => ++checks >= 3);
        Assert.Throws<InvalidOperationException>(() =>
            service.Remove(new(installed.Id, true, true)));
        Assert.True(checks >= 3);
        Assert.True(File.Exists(installed.InstalledFile));
        Assert.Equal("installed", Assert.Single(Service().List()).State);
    }

    [Fact]
    public void Missing_game_executable_or_wrong_executable_is_refused_without_any_game_write()
    {
        var bundle = WriteBundle();
        Assert.Throws<ArgumentException>(() => Service().Install(
            Request(bundle.Path, bundle.Sha) with { GameExecutablePath = "" }));
        Assert.Throws<ArgumentException>(() => Service().Install(
            Request(bundle.Path, bundle.Sha) with { GameExecutablePath = Path.Combine(_root, "launcher.lnk") }));
        Assert.Throws<InvalidOperationException>(() => Service().Install(
            Request(bundle.Path, bundle.Sha) with { GameExecutablePath = Path.Combine(_root, "missing.exe") }));
        Assert.Empty(Directory.EnumerateFiles(Mods));
        Assert.Empty(Service().List());
    }

    [Fact]
    public void Older_unbound_receipt_is_visible_but_cannot_authorize_deletion()
    {
        var bundle = WriteBundle();
        var installed = Service().Install(Request(bundle.Path, bundle.Sha));
        string receiptPath = Path.Combine(Receipts, "parux-mod-" + installed.Id + ".json");
        string text = File.ReadAllText(receiptPath);
        using var document = JsonDocument.Parse(text);
        var props = document.RootElement.EnumerateObject()
            .Where(x => x.Name != "GameExecutablePath")
            .ToDictionary(x => x.Name, x => x.Value.Clone());
        File.WriteAllText(receiptPath, JsonSerializer.Serialize(props));

        var unbound = Assert.Single(Service().List());
        Assert.Equal("unbound", unbound.State);
        Assert.Throws<ArgumentException>(() =>
            Service().Remove(new(installed.Id, true, true)));
        Assert.True(File.Exists(installed.InstalledFile));
        Assert.Single(Service().List());
    }

    [Fact]
    public void A_user_modified_mod_ZIP_is_never_deleted_and_keeps_receipt()
    {
        var bundle = WriteBundle();
        var item = Service().Install(Request(bundle.Path, bundle.Sha));
        File.AppendAllText(item.InstalledFile, "a-user-modified-this-file");
        Assert.Equal("changed", Assert.Single(Service().List()).State);
        Assert.Throws<InvalidOperationException>(() =>
            Service().Remove(new(item.Id, true, true)));
        Assert.True(File.Exists(item.InstalledFile));
        Assert.Single(Service().List());
    }

    [Fact]
    public void Missing_installed_ZIP_is_recoverable_without_deleting_other_files()
    {
        var bundle = WriteBundle();
        var item = Service().Install(Request(bundle.Path, bundle.Sha));
        File.Delete(item.InstalledFile);
        Assert.Equal("missing", Assert.Single(Service().List()).State);
        Assert.True(Service().Remove(new(item.Id, true, true)));
        Assert.Empty(Service().List());
        Assert.True(File.Exists(bundle.Path));
    }

    [Fact]
    public void Uninstalled_game_with_missing_zip_and_executable_can_clear_only_its_orphan_receipt()
    {
        var bundle = WriteBundle();
        var installed = Service().Install(Request(bundle.Path, bundle.Sha));
        string foreign = Path.Combine(Mods, "community-mod.zip");
        File.WriteAllText(foreign, "foreign user-owned content");
        File.Delete(installed.InstalledFile);
        File.Delete(GameExe);
        Assert.Equal("missing", Assert.Single(Service().List()).State);

        Assert.True(Service().Remove(new(installed.Id, Consent: true, OfflineGameClosedConfirmed: true)));
        Assert.Empty(Service().List());
        Assert.Equal("foreign user-owned content", File.ReadAllText(foreign));
        Assert.True(File.Exists(bundle.Path));
    }

    [Fact]
    public void Dangling_installed_zip_link_keeps_the_receipt_and_requires_manual_review()
    {
        var bundle = WriteBundle();
        var installed = Service().Install(Request(bundle.Path, bundle.Sha));
        File.Delete(installed.InstalledFile);
        // Windows without Developer Mode may refuse symlink creation.
        try
        {
            File.CreateSymbolicLink(installed.InstalledFile,
                Path.Combine(_root, "absent-user-owned-zip.zip"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or PlatformNotSupportedException)
        {
            return;
        }
        try
        {
            // Windows can report File.Exists differently for a dangling
            // symlink depending on filesystem/runner. The security invariant
            // is that the link is detected and the receipt is NOT forgotten.
            Assert.NotNull(new FileInfo(installed.InstalledFile).LinkTarget);
            Assert.Throws<InvalidDataException>(() =>
                Service().Remove(new(installed.Id, Consent: true, OfflineGameClosedConfirmed: true)));
            Assert.Single(Service().List());
            Assert.NotNull(new FileInfo(installed.InstalledFile).LinkTarget);
        }
        finally
        {
            File.Delete(installed.InstalledFile); // link only, never the foreign target
        }
    }

    [Fact]
    public void Game_closed_and_loader_support_are_separate_mandatory_approvals()
    {
        var bundle = WriteBundle();
        Assert.Throws<ArgumentException>(() =>
            Service().Install(Request(bundle.Path, bundle.Sha, compatible: false)));
        Assert.Throws<ArgumentException>(() =>
            Service().Install(Request(bundle.Path, bundle.Sha, closed: false)));
        _gaming = true;
        Assert.Throws<InvalidOperationException>(() =>
            Service().Install(Request(bundle.Path, bundle.Sha)));
        Assert.Throws<InvalidOperationException>(() => Service().List());
        Assert.Single(Directory.EnumerateFiles(Exports));
        _gaming = false;
        var item = Service().Install(Request(bundle.Path, bundle.Sha));
        Assert.Throws<ArgumentException>(() => Service().Remove(new(item.Id, false, true)));
        Assert.Throws<ArgumentException>(() => Service().Remove(new(item.Id, true, false)));
        _gaming = true;
        Assert.Throws<InvalidOperationException>(() => Service().Remove(new(item.Id, true, true)));
        Assert.True(File.Exists(item.InstalledFile));
    }

    [Theory]
    [InlineData("games")]
    [InlineData("Downloads")]
    [InlineData("mod")]
    [InlineData("bin")]
    [InlineData("Windows")]
    public void Cannot_deploy_into_an_arbitrary_folder(string folderName)
    {
        var bundle = WriteBundle();
        string outside = Path.Combine(_root, folderName);
        Directory.CreateDirectory(outside);
        Assert.Throws<ArgumentException>(() =>
            Service().Install(Request(bundle.Path, bundle.Sha, folder: outside)));
        Assert.Empty(Directory.EnumerateFiles(outside));
    }

    [Fact]
    public void Installing_the_same_export_twice_is_refused_without_touching_existing_mod()
    {
        var bundle = WriteBundle();
        GameModDropInReceiptDto item = Service().Install(Request(bundle.Path, bundle.Sha));
        Assert.Throws<InvalidOperationException>(() =>
            Service().Install(Request(bundle.Path, bundle.Sha)));
        Assert.Equal("installed", Assert.Single(Service().List()).State);
        Assert.Single(Directory.EnumerateFiles(Mods));
        Assert.Equal(File.ReadAllBytes(bundle.Path), File.ReadAllBytes(item.InstalledFile));
    }

    [Fact]
    public void Same_asset_with_a_different_image_is_refused_using_existing_receipt_after_restart()
    {
        var original = WriteBundle();
        var installed = Service().Install(Request(original.Path, original.Sha));
        var replacement = WriteBundle("TEXTURES/Armor.png", otherImage: true);
        string unrelated = Path.Combine(Mods, "user-owned.zip");
        File.WriteAllText(unrelated, "user-owned fixture");
        var restarted = Service();

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            restarted.Install(Request(replacement.Path, replacement.Sha, folder: Mods + Path.DirectorySeparatorChar)));
        Assert.Contains("different image", refusal.Message);
        Assert.Equal(installed.Id, Assert.Single(restarted.List()).Id);
        Assert.Single(Directory.EnumerateFiles(Receipts));
        Assert.Equal(2, Directory.EnumerateFiles(Mods).Count());
        Assert.Equal(File.ReadAllBytes(original.Path), File.ReadAllBytes(installed.InstalledFile));
        Assert.Equal("user-owned fixture", File.ReadAllText(unrelated));

        Assert.True(restarted.Remove(new(installed.Id, true, true)));
        Assert.Equal("installed", restarted.Install(Request(replacement.Path, replacement.Sha)).State);
        Assert.Equal("user-owned fixture", File.ReadAllText(unrelated));
    }

    [Fact]
    public void Repackaging_the_same_image_does_not_make_it_an_independent_overlay()
    {
        var original = WriteBundle();
        var duplicate = WriteBundle("Textures/armor.png", title: "Another package title");
        Assert.NotEqual(original.Sha, duplicate.Sha);
        var item = Service().Install(Request(original.Path, original.Sha));
        var refusal = Assert.Throws<InvalidOperationException>(() =>
            Service().Install(Request(duplicate.Path, duplicate.Sha)));
        Assert.Contains("same image", refusal.Message);
        Assert.Equal(item.Id, Assert.Single(Service().List()).Id);
    }

    [Fact]
    public void Different_assets_and_distinct_mod_directories_do_not_block_each_other()
    {
        var original = WriteBundle();
        var differentAsset = WriteBundle("textures/helmet.png", otherImage: true);
        var anotherFolder = Path.Combine(_root, "Alternate loader", "addons");
        Directory.CreateDirectory(anotherFolder);
        var sameAsset = WriteBundle(otherImage: true);

        var service = Service();
        service.Install(Request(original.Path, original.Sha));
        service.Install(Request(differentAsset.Path, differentAsset.Sha));
        service.Install(Request(sameAsset.Path, sameAsset.Sha, folder: anotherFolder));
        Assert.Equal(2, Directory.EnumerateFiles(Mods).Count());
        Assert.Single(Directory.EnumerateFiles(anotherFolder));
        Assert.Equal(3, service.List().Count);
    }

    [Fact]
    public void Tampered_recorded_bundle_is_unknown_and_cannot_authorize_another_overlay()
    {
        var original = WriteBundle();
        var installed = Service().Install(Request(original.Path, original.Sha));
        File.AppendAllText(installed.InstalledFile, "fixture changed after install");
        byte[] changed = File.ReadAllBytes(installed.InstalledFile);
        var candidate = WriteBundle("textures/helmet.png");

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            Service().Install(Request(candidate.Path, candidate.Sha)));
        Assert.Contains("could not verify", refusal.Message);
        Assert.Equal("changed", Assert.Single(Service().List()).State);
        Assert.Single(Directory.EnumerateFiles(Receipts));
        Assert.Equal(changed, File.ReadAllBytes(Assert.Single(Directory.EnumerateFiles(Mods))));
    }

    [Fact]
    public void Damaged_receipt_is_unknown_only_in_the_folder_with_its_exact_mod_file()
    {
        var original = WriteBundle();
        var item = Service().Install(Request(original.Path, original.Sha));
        string receipt = Assert.Single(Directory.EnumerateFiles(Receipts));
        File.WriteAllText(receipt, "{ invalid fixture");
        var candidate = WriteBundle("textures/helmet.png");
        string anotherFolder = Path.Combine(_root, "Clean loader", "mods");
        Directory.CreateDirectory(anotherFolder);

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            Service().Install(Request(candidate.Path, candidate.Sha)));
        Assert.Contains("could not verify", refusal.Message);
        Assert.Equal(item.InstalledFile, Assert.Single(Directory.EnumerateFiles(Mods)));
        Assert.Equal("{ invalid fixture", File.ReadAllText(receipt));
        Assert.Equal("installed", Service().Install(Request(candidate.Path, candidate.Sha, folder: anotherFolder)).State);
    }

    [Fact]
    public void Clear_preview_binds_exact_export_and_folder_without_initializing_receipts()
    {
        Directory.Delete(Receipts);
        var candidate = WriteBundle("textures/Helmet.png");
        string userOwned = Path.Combine(Mods, "user-owned.zip");
        File.WriteAllText(userOwned, "unrelated fixture");
        byte[] before = File.ReadAllBytes(candidate.Path);
        _gameRunning = true; // Preview does not claim that installation can proceed.
        var result = Service().Preview(new(candidate.Path, candidate.Sha.ToUpperInvariant(),
            Mods + Path.DirectorySeparatorChar));

        Assert.Equal("clear", result.State);
        Assert.Equal(candidate.Sha, result.BundleSha256);
        Assert.Equal(Mods, result.TargetModFolder);
        Assert.Equal("textures/Helmet.png", result.RelativeAssetPath);
        Assert.False(Directory.Exists(Receipts));
        Assert.Equal(userOwned, Assert.Single(Directory.EnumerateFiles(Mods)));
        Assert.Equal("unrelated fixture", File.ReadAllText(userOwned));
        Assert.Equal(before, File.ReadAllBytes(candidate.Path));
    }

    [Fact]
    public void Preview_distinguishes_duplicate_conflict_and_unverified_existing_receipts()
    {
        var original = WriteBundle();
        var installed = Service().Install(Request(original.Path, original.Sha));
        var duplicate = WriteBundle("Textures/armor.png", title: "Repackaged duplicate");
        var conflict = WriteBundle("TEXTURES/Armor.png", otherImage: true);
        var distinct = WriteBundle("textures/helmet.png");
        var service = Service();

        Assert.Equal("duplicate", service.Preview(new(duplicate.Path, duplicate.Sha, Mods)).State);
        Assert.Equal("conflict", service.Preview(new(conflict.Path, conflict.Sha, Mods)).State);
        Assert.Equal("clear", service.Preview(new(distinct.Path, distinct.Sha, Mods)).State);
        Assert.Single(Directory.EnumerateFiles(Receipts));

        File.AppendAllText(installed.InstalledFile, "fixture changed");
        byte[] changed = File.ReadAllBytes(installed.InstalledFile);
        Assert.Equal("unverified", service.Preview(new(distinct.Path, distinct.Sha, Mods)).State);
        Assert.Equal(changed, File.ReadAllBytes(Assert.Single(Directory.EnumerateFiles(Mods))));
        Assert.Single(Directory.EnumerateFiles(Receipts));
    }

    [Fact]
    public void A_clear_preview_is_not_a_lease_and_install_rechecks_under_its_gate()
    {
        var candidate = WriteBundle(otherImage: true);
        var service = Service();
        Assert.Equal("clear", service.Preview(new(candidate.Path, candidate.Sha, Mods)).State);

        var competitor = WriteBundle();
        var installed = service.Install(Request(competitor.Path, competitor.Sha));
        Assert.Contains("different image", Assert.Throws<InvalidOperationException>(() =>
            service.Install(Request(candidate.Path, candidate.Sha))).Message);
        Assert.Equal(installed.InstalledFile, Assert.Single(Directory.EnumerateFiles(Mods)));
        Assert.Single(Directory.EnumerateFiles(Receipts));
    }

    [Fact]
    public void Preview_rejects_mismatched_hash_wrong_target_or_gaming_without_writes()
    {
        var candidate = WriteBundle();
        var service = Service();
        Assert.Throws<InvalidOperationException>(() => service.Preview(new(candidate.Path, new string('0', 64), Mods)));
        Assert.Throws<ArgumentException>(() => service.Preview(new(candidate.Path, candidate.Sha, _root)));
        _gaming = true;
        Assert.Throws<InvalidOperationException>(() => service.Preview(new(candidate.Path, candidate.Sha, Mods)));
        Assert.Empty(Directory.EnumerateFiles(Mods));
        Assert.Empty(Directory.EnumerateFiles(Receipts));
    }

    [Theory]
    [InlineData("desktop", HttpStatusCode.OK)]
    [InlineData("browser", HttpStatusCode.Forbidden)]
    [InlineData("paired", HttpStatusCode.Forbidden)]
    public async Task Preview_route_is_owner_only_and_returns_scoped_evidence(string role, HttpStatusCode expected)
    {
        const string endpoint = "/api/v1/gaming/mods/drop-in/preview";
        var candidate = WriteBundle();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        RegisterDropInFixture(builder, Service());
        // Other mapped routes need their types registered for binding inference;
        // the preview route cannot touch these dependency factories.
        builder.Services.AddSingleton<GameAssetModService>(_ => throw new InvalidOperationException("Unused fixture"));
        builder.Services.AddSingleton<LocalRuntimeService>(_ => throw new InvalidOperationException("Unused fixture"));
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Items["PaRuXOwner"] = role; // owner stamp supplied by the isolated test host
            await next(context);
        });
        app.MapGameAssetModEndpoints();
        await app.StartAsync();

        var routeBuilder = (IEndpointRouteBuilder)app;
        var endpointMetadata = Assert.Single(routeBuilder.DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>(), route => route.RoutePattern.RawText == endpoint).Metadata;
        Assert.Equal(16_384L, endpointMetadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize);

        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync(endpoint,
            new GameModDropInPreviewRequest(candidate.Path, candidate.Sha, Mods));
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            var result = Assert.IsType<GameModDropInPreviewDto>(await response.Content.ReadFromJsonAsync<GameModDropInPreviewDto>());
            Assert.Equal(new GameModDropInPreviewDto(candidate.Sha, Mods, "textures/armor.png", "clear"), result);
        }
        Assert.Empty(Directory.EnumerateFiles(Mods));
        Assert.Empty(Directory.EnumerateFiles(Receipts));
    }

    private static GameModDropInArchiveRequest ArchiveRequest(GameModDropInReceiptDto receipt) =>
        new(receipt.Id, receipt.InstalledSha256, Consent: true, OfflineGameClosedConfirmed: true);

    [Fact]
    public void Staging_keeps_the_installed_mod_and_writes_a_verified_non_ZIP_backup_outside_the_loader()
    {
        var bundle = WriteBundle();
        var installed = Service().Install(Request(bundle.Path, bundle.Sha));
        string originalFile = Path.Combine(Mods, "user-owned.zip");
        File.WriteAllText(originalFile, "unrelated mod");
        var request = ArchiveRequest(installed);

        var staged = Service().StageDisable(request);
        Assert.Equal("installed", staged.State); // no game mutation
        Assert.Equal("staged", staged.ArchiveState);
        var restarted = Service();
        Assert.Equal("staged", Assert.Single(restarted.List()).ArchiveState);
        Assert.Equal(staged, restarted.StageDisable(request)); // safe retry
        string archive = Assert.Single(Directory.EnumerateFiles(Receipts, "*.inactive-backup"));
        Assert.Equal(File.ReadAllBytes(installed.InstalledFile), File.ReadAllBytes(archive));
        Assert.DoesNotContain(archive, Directory.EnumerateFiles(Mods));
        Assert.Equal("unrelated mod", File.ReadAllText(originalFile));
        Assert.Throws<InvalidOperationException>(() => restarted.Remove(new(installed.Id, true, true)));
        Assert.True(File.Exists(installed.InstalledFile));
        Assert.True(File.Exists(archive));
    }

    [Fact]
    public void Game_relaunch_before_archive_publish_leaves_verifiable_pending_copy_and_active_mod()
    {
        var bundle = WriteBundle();
        var installed = Service().Install(Request(bundle.Path, bundle.Sha));
        var request = ArchiveRequest(installed);
        int checks = 0;
        var interrupted = new GameModDropInService(() => false, Exports, Receipts, _ => ++checks >= 3);

        Assert.Throws<InvalidOperationException>(() => interrupted.StageDisable(request));
        Assert.Equal(3, checks);
        var restarted = Service();
        var visible = Assert.Single(restarted.List());
        Assert.Equal("pending", visible.ArchiveState);
        Assert.Equal("installed", visible.State);
        string pending = Assert.Single(Directory.EnumerateFiles(Receipts, "*.inactive-backup.partial"));
        Assert.Equal(File.ReadAllBytes(installed.InstalledFile), File.ReadAllBytes(pending));
        Assert.Throws<InvalidOperationException>(() => restarted.Remove(new(installed.Id, true, true)));
        Assert.Equal("staged", restarted.StageDisable(request).ArchiveState);
        Assert.False(File.Exists(pending));
        Assert.True(File.Exists(installed.InstalledFile));
    }

    [Fact]
    public void Changed_or_incomplete_pending_backup_is_unverified_and_retained()
    {
        var bundle = WriteBundle();
        var installed = Service().Install(Request(bundle.Path, bundle.Sha));
        string pending = Path.Combine(Receipts, "parux-mod-" + installed.Id + ".inactive-backup.partial");
        File.WriteAllText(pending, "incomplete fixture");
        var restarted = Service();

        Assert.Equal("unverified", Assert.Single(restarted.List()).ArchiveState);
        Assert.Throws<InvalidOperationException>(() => restarted.StageDisable(ArchiveRequest(installed)));
        Assert.Equal("incomplete fixture", File.ReadAllText(pending));
        Assert.Equal(File.ReadAllBytes(bundle.Path), File.ReadAllBytes(installed.InstalledFile));
        Assert.Empty(Directory.EnumerateFiles(Receipts, "*.inactive-backup"));
    }

    [Fact]
    public void Staging_refuses_an_archive_root_inside_the_loader_or_game_tree()
    {
        var bundle = WriteBundle();
        string nested = Path.Combine(Path.GetDirectoryName(Mods)!, "misconfigured-receipts");
        var service = new GameModDropInService(() => false, Exports, nested, _ => false);
        var installed = service.Install(Request(bundle.Path, bundle.Sha));

        var refusal = Assert.Throws<InvalidOperationException>(() => service.StageDisable(ArchiveRequest(installed)));
        Assert.Contains("safely outside", refusal.Message);
        Assert.Equal("none", Assert.Single(service.List()).ArchiveState);
        Assert.Single(Directory.EnumerateFiles(nested));
        Assert.Equal(File.ReadAllBytes(bundle.Path), File.ReadAllBytes(installed.InstalledFile));
    }

    [Fact]
    public void Staging_requires_distinct_consent_exact_receipt_and_offline_stopped_game()
    {
        var bundle = WriteBundle();
        var service = Service();
        var installed = service.Install(Request(bundle.Path, bundle.Sha));
        var request = ArchiveRequest(installed);
        Assert.Throws<ArgumentException>(() => service.StageDisable(request with { Consent = false }));
        Assert.Throws<ArgumentException>(() => service.StageDisable(request with { OfflineGameClosedConfirmed = false }));
        Assert.Throws<InvalidOperationException>(() => service.StageDisable(request with { InstalledSha256 = new string('0', 64) }));
        _gameRunning = true;
        Assert.Throws<InvalidOperationException>(() => service.StageDisable(request));
        _gameRunning = false;
        _gaming = true;
        Assert.Throws<InvalidOperationException>(() => service.StageDisable(request));
        _gaming = false;
        Assert.Equal("none", Assert.Single(service.List()).ArchiveState);
        Assert.Single(Directory.EnumerateFiles(Receipts));
        Assert.True(File.Exists(installed.InstalledFile));
    }

    [Theory]
    [InlineData("desktop", true, true, false, false, HttpStatusCode.OK)]
    [InlineData("browser", true, true, false, false, HttpStatusCode.Forbidden)]
    [InlineData("paired", true, true, false, false, HttpStatusCode.Forbidden)]
    [InlineData("desktop", false, true, false, false, HttpStatusCode.BadRequest)]
    [InlineData("desktop", true, false, false, false, HttpStatusCode.BadRequest)]
    [InlineData("desktop", true, true, true, false, HttpStatusCode.Conflict)]
    [InlineData("desktop", true, true, false, true, HttpStatusCode.Conflict)]
    public async Task Stage_backup_route_is_owner_only_and_does_not_detach_the_installed_mod(
        string role, bool consent, bool closed, bool gameRunning, bool gaming, HttpStatusCode expected)
    {
        const string endpoint = "/api/v1/gaming/mods/drop-in/stage-backup";
        var bundle = WriteBundle();
        var service = Service();
        var installed = service.Install(Request(bundle.Path, bundle.Sha));
        byte[] before = File.ReadAllBytes(installed.InstalledFile);
        _gameRunning = gameRunning;
        _gaming = gaming;

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        RegisterDropInFixture(builder, service);
        builder.Services.AddSingleton<GameAssetModService>(_ => throw new InvalidOperationException("Unused fixture"));
        builder.Services.AddSingleton<LocalRuntimeService>(_ => throw new InvalidOperationException("Unused fixture"));
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Items["PaRuXOwner"] = role; // owner stamp supplied by the isolated test host
            await next(context);
        });
        app.MapGameAssetModEndpoints();
        await app.StartAsync();

        var routeBuilder = (IEndpointRouteBuilder)app;
        var endpointMetadata = Assert.Single(routeBuilder.DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>(), route => route.RoutePattern.RawText == endpoint).Metadata;
        Assert.Equal(8_192L, endpointMetadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize);

        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync(endpoint, ArchiveRequest(installed) with
        { Consent = consent, OfflineGameClosedConfirmed = closed });
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            var result = Assert.IsType<GameModDropInReceiptDto>(await response.Content.ReadFromJsonAsync<GameModDropInReceiptDto>());
            Assert.Equal(installed.Id, result.Id);
            Assert.Equal(installed.InstalledSha256, result.InstalledSha256);
            Assert.Equal("installed", result.State);
            Assert.Equal("staged", result.ArchiveState);
            string backup = Assert.Single(Directory.EnumerateFiles(Receipts, "*.inactive-backup"));
            Assert.Equal(before, File.ReadAllBytes(backup));
            string body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(".inactive-backup", body);
        }
        else
        {
            Assert.Empty(Directory.EnumerateFiles(Receipts, "*.inactive-backup*"));
        }
        Assert.Equal(installed.InstalledFile, Assert.Single(Directory.EnumerateFiles(Mods)));
        Assert.Equal(before, File.ReadAllBytes(installed.InstalledFile));
    }

    [Fact]
    public void An_occupied_recorded_zip_path_is_unsafe_not_missing_and_keeps_its_receipt()
    {
        var bundle = WriteBundle();
        var installed = Service().Install(Request(bundle.Path, bundle.Sha));
        File.Delete(installed.InstalledFile); // remove only the inert fixture copy
        Directory.CreateDirectory(installed.InstalledFile);
        string occupant = Path.Combine(installed.InstalledFile, "user-owned-note.txt");
        File.WriteAllText(occupant, "fixture occupant");

        var restarted = Service();
        var observed = Assert.Single(restarted.List());
        Assert.Equal("unsafe", observed.State);
        Assert.Contains("occupied", observed.Advisory);
        Assert.Throws<InvalidDataException>(() => restarted.Remove(new(installed.Id, true, true)));
        Assert.Equal(installed.Id, Assert.Single(restarted.List()).Id);
        Assert.Equal("fixture occupant", File.ReadAllText(occupant));
        Assert.Single(Directory.EnumerateFiles(Receipts, "*.json"));
    }

    [Fact]
    public void Missing_zip_with_verified_recovery_copy_is_backup_only_not_a_confirmed_disable()
    {
        var bundle = WriteBundle();
        var installed = Service().Install(Request(bundle.Path, bundle.Sha));
        Service().StageDisable(ArchiveRequest(installed));
        File.Delete(installed.InstalledFile); // simulate an externally absent fixture, not a disable action

        var restarted = Service();
        var observed = Assert.Single(restarted.List());
        Assert.Equal("backup-only", observed.State);
        Assert.Equal("staged", observed.ArchiveState);
        Assert.Contains("not a recorded disable", observed.Advisory);
        Assert.Contains("will not restore it automatically", observed.Advisory);
        Assert.Throws<InvalidOperationException>(() => restarted.Remove(new(installed.Id, true, true)));
        Assert.Single(Directory.EnumerateFiles(Receipts, "*.json"));
        var recovery = Assert.Single(Directory.EnumerateFiles(Receipts, "*.inactive-backup"));
        Assert.Equal(File.ReadAllBytes(bundle.Path), File.ReadAllBytes(recovery));
        Assert.Empty(Directory.EnumerateFiles(Mods));
    }

    [Fact]
    public void Missing_zip_with_unverified_backup_reports_recovery_needed_without_changing_files()
    {
        var bundle = WriteBundle();
        var installed = Service().Install(Request(bundle.Path, bundle.Sha));
        Service().StageDisable(ArchiveRequest(installed));
        File.Delete(installed.InstalledFile);
        var recovery = Assert.Single(Directory.EnumerateFiles(Receipts, "*.inactive-backup"));
        File.WriteAllText(recovery, "incomplete recovery fixture");

        var restarted = Service();
        var observed = Assert.Single(restarted.List());
        Assert.Equal("missing", observed.State);
        Assert.Equal("unverified", observed.ArchiveState);
        Assert.Contains("Preserve the receipt", observed.Advisory);
        Assert.Throws<InvalidOperationException>(() => restarted.Remove(new(installed.Id, true, true)));
        Assert.Equal("incomplete recovery fixture", File.ReadAllText(recovery));
        Assert.Single(Directory.EnumerateFiles(Receipts, "*.json"));
        Assert.Empty(Directory.EnumerateFiles(Mods));
    }

    private (GameModDropInReceiptDto Receipt, string Backup, string Journal) NewBackupOnlyFixture()
    {
        var bundle = WriteBundle();
        var service = Service();
        var installed = service.Install(Request(bundle.Path, bundle.Sha));
        service.StageDisable(ArchiveRequest(installed));
        // Externally remove only the inert fixture to observe backup-only state.
        File.Delete(installed.InstalledFile);
        Assert.Equal("backup-only", Assert.Single(service.List()).State);
        return (installed, Assert.Single(Directory.EnumerateFiles(Receipts, "*.inactive-backup")),
            Assert.Single(Directory.EnumerateFiles(Receipts, "*.json")));
    }

    private static GameModDropInRestoreRequest RestoreRequest(GameModDropInReceiptDto receipt) =>
        new(receipt.Id, receipt.InstalledSha256, Consent: true, OfflineGameClosedConfirmed: true);

    [Fact]
    public void Restore_recreates_exact_recorded_zip_from_verified_backup_without_changing_source_or_receipt()
    {
        var fixture = NewBackupOnlyFixture();
        byte[] source = File.ReadAllBytes(fixture.Backup);
        byte[] journal = File.ReadAllBytes(fixture.Journal);
        string unrelated = Path.Combine(Mods, "user-owned.zip");
        File.WriteAllText(unrelated, "unrelated inert fixture");
        var restarted = Service();

        var restored = restarted.RestoreBackup(RestoreRequest(fixture.Receipt));
        Assert.Equal("installed", restored.State);
        Assert.Equal("staged", restored.ArchiveState);
        Assert.Equal(fixture.Receipt.Id, restored.Id);
        Assert.Equal(fixture.Receipt.InstalledFile, restored.InstalledFile);
        Assert.Equal(source, File.ReadAllBytes(restored.InstalledFile));
        Assert.Equal(source, File.ReadAllBytes(fixture.Backup));
        Assert.Equal(journal, File.ReadAllBytes(fixture.Journal));
        Assert.Equal("unrelated inert fixture", File.ReadAllText(unrelated));
        Assert.Empty(Directory.EnumerateFiles(Mods, "*.restore.partial"));
        // A live target, even the same bytes, must not be overwritten.
        Assert.Throws<InvalidOperationException>(() => restarted.RestoreBackup(RestoreRequest(fixture.Receipt)));
    }

    [Fact]
    public void Restore_refuses_unreviewed_sha_consent_game_mode_or_process_without_staging()
    {
        var fixture = NewBackupOnlyFixture();
        var restart = Service();
        GameModDropInRestoreRequest request = RestoreRequest(fixture.Receipt);
        Assert.Throws<ArgumentException>(() => restart.RestoreBackup(request with { Consent = false }));
        Assert.Throws<ArgumentException>(() => restart.RestoreBackup(request with { OfflineGameClosedConfirmed = false }));
        Assert.Throws<InvalidOperationException>(() => restart.RestoreBackup(request with { InstalledSha256 = new string('0', 64) }));
        _gameRunning = true;
        Assert.Throws<InvalidOperationException>(() => restart.RestoreBackup(request));
        _gameRunning = false;
        _gaming = true;
        Assert.Throws<InvalidOperationException>(() => restart.RestoreBackup(request));
        _gaming = false;
        Assert.Empty(Directory.EnumerateFiles(Mods));
        Assert.Equal("backup-only", Assert.Single(restart.List()).State);
        Assert.True(File.Exists(fixture.Backup));
        Assert.True(File.Exists(fixture.Journal));
    }

    [Fact]
    public void Restore_rechecks_conflicts_with_a_different_recorded_overlay()
    {
        var fixture = NewBackupOnlyFixture();
        var rival = WriteBundle(otherImage: true);
        var installed = Service().Install(Request(rival.Path, rival.Sha));
        byte[] before = File.ReadAllBytes(installed.InstalledFile);

        var refused = Assert.Throws<InvalidOperationException>(() => Service().RestoreBackup(RestoreRequest(fixture.Receipt)));
        Assert.Contains("same asset", refused.Message);
        Assert.Equal(before, File.ReadAllBytes(installed.InstalledFile));
        Assert.False(File.Exists(fixture.Receipt.InstalledFile));
        Assert.Empty(Directory.EnumerateFiles(Mods, "*.restore.partial"));
        Assert.True(File.Exists(fixture.Backup));
        Assert.True(File.Exists(fixture.Journal));
    }

    [Fact]
    public void Interrupted_restore_preserves_exact_pending_copy_and_requires_fresh_consent_for_retry()
    {
        var fixture = NewBackupOnlyFixture();
        int checks = 0;
        var interrupted = new GameModDropInService(() => false, Exports, Receipts, _ => ++checks >= 3);

        Assert.Throws<InvalidOperationException>(() => interrupted.RestoreBackup(RestoreRequest(fixture.Receipt)));
        Assert.False(File.Exists(fixture.Receipt.InstalledFile));
        string pending = Assert.Single(Directory.EnumerateFiles(Mods, "*.restore.partial"));
        Assert.Equal(File.ReadAllBytes(fixture.Backup), File.ReadAllBytes(pending));
        Assert.Equal("backup-only", Assert.Single(Service().List()).State);
        Assert.Throws<ArgumentException>(() => Service().RestoreBackup(RestoreRequest(fixture.Receipt) with { Consent = false }));
        Assert.True(File.Exists(pending));

        var restored = Service().RestoreBackup(RestoreRequest(fixture.Receipt));
        Assert.Equal("installed", restored.State);
        Assert.False(File.Exists(pending)); // same-directory publication, not cleanup/deletion of a mod
        Assert.True(File.Exists(fixture.Backup));
        Assert.True(File.Exists(fixture.Journal));
    }

    [Theory]
    [InlineData("archive")]
    [InlineData("pending")]
    [InlineData("occupied")]
    public void A_changed_backup_stage_or_target_is_not_overwritten_at_the_publish_boundary(string change)
    {
        var fixture = NewBackupOnlyFixture();
        string? changed = null;
        int checks = 0;
        var racing = new GameModDropInService(() => false, Exports, Receipts, _ =>
        {
            if (++checks == 3)
            {
                changed = change switch
                {
                    "archive" => fixture.Backup,
                    "pending" => Assert.Single(Directory.EnumerateFiles(Mods, "*.restore.partial")),
                    _ => fixture.Receipt.InstalledFile
                };
                File.WriteAllText(changed, "changed inert fixture");
            }
            return false;
        });

        Assert.Throws<InvalidOperationException>(() => racing.RestoreBackup(RestoreRequest(fixture.Receipt)));
        Assert.NotNull(changed);
        Assert.Equal("changed inert fixture", File.ReadAllText(changed));
        Assert.Equal(change == "occupied", File.Exists(fixture.Receipt.InstalledFile));
        Assert.Single(Directory.EnumerateFiles(Mods, "*.restore.partial"));
        Assert.True(File.Exists(fixture.Backup));
        Assert.True(File.Exists(fixture.Journal));
    }

    [Theory]
    [InlineData("desktop", HttpStatusCode.OK)]
    [InlineData("browser", HttpStatusCode.Forbidden)]
    [InlineData("paired", HttpStatusCode.Forbidden)]
    public async Task Restore_route_is_owner_only_and_returns_verified_installed_and_staged_state(string role, HttpStatusCode expected)
    {
        const string endpoint = "/api/v1/gaming/mods/drop-in/restore-backup";
        var fixture = NewBackupOnlyFixture();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        RegisterDropInFixture(builder, Service());
        builder.Services.AddSingleton<GameAssetModService>(_ => throw new InvalidOperationException("Unused fixture"));
        builder.Services.AddSingleton<LocalRuntimeService>(_ => throw new InvalidOperationException("Unused fixture"));
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Items["PaRuXOwner"] = role;
            await next(context);
        });
        app.MapGameAssetModEndpoints();
        await app.StartAsync();

        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>();
        Assert.Equal(8_192L, Assert.Single(endpoints, route => route.RoutePattern.RawText == endpoint)
            .Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize);
        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync(endpoint, RestoreRequest(fixture.Receipt));
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            var result = Assert.IsType<GameModDropInReceiptDto>(await response.Content.ReadFromJsonAsync<GameModDropInReceiptDto>());
            Assert.Equal("installed", result.State);
            Assert.Equal("staged", result.ArchiveState);
            Assert.Equal(fixture.Receipt.InstalledSha256, result.InstalledSha256);
            Assert.Equal(File.ReadAllBytes(fixture.Backup), File.ReadAllBytes(result.InstalledFile));
        }
        else Assert.Empty(Directory.EnumerateFiles(Mods));
        Assert.True(File.Exists(fixture.Backup));
        Assert.True(File.Exists(fixture.Journal));
    }

    [Fact]
    public void Missing_mod_folder_can_clear_an_orphaned_receipt_after_consent()
    {
        var bundle = WriteBundle();
        GameModDropInReceiptDto item = Service().Install(Request(bundle.Path, bundle.Sha));
        Directory.Delete(Mods, recursive: true);
        Assert.Equal("unsafe", Assert.Single(Service().List()).State);
        Assert.True(Service().Remove(new(item.Id, true, true)));
        Assert.Empty(Service().List());
        Assert.False(Directory.Exists(Mods));
    }

    [Fact]
    public void A_tampered_source_or_executable_ZIP_cannot_be_placed()
    {
        var bundle = WriteBundle();
        Assert.Throws<InvalidOperationException>(() =>
            Service().Install(Request(bundle.Path, new string('0', 64))));
        Assert.Empty(Directory.EnumerateFiles(Mods));
        var malicious = WriteBundle(extraExecutable: true);
        Assert.Throws<InvalidDataException>(() =>
            Service().Install(Request(malicious.Path, malicious.Sha)));
        Assert.Empty(Service().List());
        Assert.Empty(Directory.EnumerateFiles(Mods));
    }

    [Fact]
    public void Traversal_in_archive_manifest_is_refused()
    {
        var bundle = WriteBundle("../outside.png");
        Assert.Throws<ArgumentException>(() =>
            Service().Install(Request(bundle.Path, bundle.Sha)));
        Assert.False(File.Exists(Path.Combine(_root, "outside.png")));
        Assert.Empty(Service().List());
    }
}
