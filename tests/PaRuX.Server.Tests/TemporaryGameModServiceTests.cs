using System;
using System.IO;
using System.Linq;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Pure synthetic local files; no game launches, P2P or kernel process suspension.</summary>
public sealed class TemporaryGameModServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-temp-mod-" + Guid.NewGuid().ToString("N"));
    private readonly string _gameId = "game-" + new string('a', 32);
    private readonly DateTime _started = new(2026, 11, 05, 10, 0, 0, DateTimeKind.Utc);
    private ManualGameLibrary _library = null!;
    private bool _paused = true;
    private bool _alive = true;
    private string _entryId = "";
    private string ManagedRoot => Path.Combine(_root, "portable-games");
    private string Config => Path.Combine(ManagedRoot, _gameId, "config", "settings.ini");
    private string Backups => Path.Combine(_root, "temp-mod-backups");

    public TemporaryGameModServiceTests()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Config)!);
        File.WriteAllText(Path.Combine(ManagedRoot, _gameId, "Demo.exe"), "inert bytes");
        File.WriteAllText(Config, "[video]\nbrightness=1\n");
        _library = new ManualGameLibrary(Path.Combine(_root, "games.json"));
        _entryId = _library.Add(new AddManualGameRequest("Synthetic Game",
            Path.Combine(ManagedRoot, _gameId, "Demo.exe"))).Id;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception) { }
    }

    private TemporaryGameModService Service() =>
        new(_library, ManagedRoot, Backups, (pid, started, exe) =>
            _paused && pid == 999999 && QuickResumePolicy.SameProcess(_started, started)
                && exe.EndsWith("Demo.exe", StringComparison.OrdinalIgnoreCase),
            (_, _) => _alive);

    private GameModProposalRequest Proposed(string path = "config/settings.ini", bool offline = true) =>
        new(_entryId, 999999, _started, path, "[video]\nbrightness=2\n", offline);

    [Fact]
    public void Preview_only_reads_then_explicit_apply_and_restore_preserve_the_original()
    {
        var service = Service();
        string baseline = File.ReadAllText(Config);
        GameModPreviewDto preview = service.Preview(Proposed());
        Assert.Equal(baseline, preview.OriginalText);
        Assert.Equal("[video]\nbrightness=2\n", preview.ProposedText);
        Assert.Equal(baseline, File.ReadAllText(Config));
        var pending = Assert.Single(service.ListPreviews());
        Assert.Equal(preview.PreviewId, pending.PreviewId);
        Assert.Equal(baseline, pending.OriginalText);
        Assert.Equal(preview.ProposedText, pending.ProposedText);

        Assert.Throws<ArgumentException>(() =>
            service.Apply(new GameModApplyRequest(preview.PreviewId, Consent: false)));
        Assert.Equal(baseline, File.ReadAllText(Config));

        GameTemporaryModDto applied = service.Apply(new(preview.PreviewId, true));
        Assert.Equal("[video]\nbrightness=2\n", File.ReadAllText(Config));
        Assert.Single(service.List());
        Assert.Empty(service.ListPreviews()); // Preview token was single-use.
        Assert.Equal(applied.Id, Assert.Single(Service().List()).Id);

        Assert.True(Service().Restore(new GameModRestoreRequest(applied.Id, true)));
        Assert.Equal(baseline, File.ReadAllText(Config));
        Assert.Empty(service.List());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Apply_does_not_change_config_if_the_library_selection_changes_at_final_pause_check(bool sameFolder)
    {
        string original = File.ReadAllText(Config);
        string folder = Path.Combine(ManagedRoot, sameFolder ? _gameId : "game-" + new string('b', 32));
        string replacementExe = Path.Combine(folder, "Replacement.exe");
        string replacementConfig = Path.Combine(folder, "config", "settings.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(replacementConfig)!);
        File.WriteAllText(replacementExe, "inert replacement");
        if (!sameFolder) File.WriteAllText(replacementConfig, original);
        bool applying = false;
        int applyChecks = 0;
        var service = new TemporaryGameModService(_library, ManagedRoot, Backups, (_, _, _) =>
        {
            if (applying && ++applyChecks == 2)
                Assert.NotNull(_library.Update(_entryId, new UpdateManualGameRequest("Replacement", replacementExe)));
            return true;
        }, (_, _) => true);

        var preview = service.Preview(Proposed());
        applying = true;
        Assert.Throws<InvalidOperationException>(() => service.Apply(new(preview.PreviewId, true)));
        Assert.Equal(original, File.ReadAllText(Config));
        Assert.Equal(original, File.ReadAllText(replacementConfig));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Config)!, "*.tmp"));
        Assert.Single(service.List());
    }

    [Fact]
    public void Auto_recovery_never_edits_a_live_game_then_restores_after_exit()
    {
        var service = Service();
        string original = File.ReadAllText(Config);
        var applied = service.Apply(new(service.Preview(Proposed()).PreviewId, true));
        Assert.Equal(0, service.RestoreExited()); // captured PID is still alive
        Assert.Single(service.List());
        _alive = false;
        Assert.Equal(1, Service().RestoreExited()); // survives service restart
        Assert.Equal(original, File.ReadAllText(Config));
        Assert.Empty(service.List());
        Assert.Equal(0, service.RestoreExited()); // idempotent after restart
    }

    [Fact]
    public void Manual_restore_preserves_the_receipt_if_the_game_resumes_before_commit()
    {
        var service = Service();
        var applied = service.Apply(new(service.Preview(Proposed()).PreviewId, true));
        int pauseChecks = 0;
        var recovering = new TemporaryGameModService(_library, ManagedRoot, Backups,
            (_, _, _) => ++pauseChecks == 1, (_, _) => true);

        Assert.Throws<InvalidOperationException>(() => recovering.Restore(new(applied.Id, true)));
        Assert.Equal("[video]\nbrightness=2\n", File.ReadAllText(Config));
        Assert.Single(recovering.List());
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Config)!, "*.tmp"));
    }

    [Fact]
    public void Preexisting_restore_staging_does_not_get_overwritten_or_removed()
    {
        var service = Service();
        var applied = service.Apply(new(service.Preview(Proposed()).PreviewId, true));
        string oldStage = Config + ".parux-restore-" + applied.Id + ".tmp";
        File.WriteAllText(oldStage, "retained external staging");

        Assert.True(service.Restore(new(applied.Id, true)));
        Assert.Equal("retained external staging", File.ReadAllText(oldStage));
        Assert.Equal("[video]\nbrightness=1\n", File.ReadAllText(Config));
    }

    [Fact]
    public void Automatic_restore_defers_if_gaming_starts_while_rechecking_the_game()
    {
        var service = Service();
        service.Apply(new(service.Preview(Proposed()).PreviewId, true));
        bool gaming = false;
        int checks = 0;
        var recovering = new TemporaryGameModService(_library, ManagedRoot, Backups,
            (_, _, _) => false, (_, _) =>
            {
                if (++checks == 3) gaming = true;
                return false;
            }, () => gaming);

        Assert.Equal(0, recovering.RestoreExited());
        Assert.True(gaming);
        Assert.Equal("[video]\nbrightness=2\n", File.ReadAllText(Config));
        Assert.Single(recovering.List());
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Config)!, "*.tmp"));
        gaming = false;
        Assert.Equal(1, recovering.RestoreExited());
        Assert.Equal("[video]\nbrightness=1\n", File.ReadAllText(Config));
    }

    [Fact]
    public void Auto_recovery_keeps_conflicting_user_change_and_original_receipt()
    {
        var service = Service();
        service.Apply(new(service.Preview(Proposed()).PreviewId, true));
        File.WriteAllText(Config, "[video]\\nbrightness=custom\\n");
        _alive = false;
        Assert.Equal(0, Service().RestoreExited());
        Assert.Equal("[video]\\nbrightness=custom\\n", File.ReadAllText(Config));
        Assert.Single(service.List());
    }

    [Fact]
    public void Safe_key_patch_preserves_all_unrelated_ini_text_and_is_preview_only()
    {
        var service = Service();
        string original = "[video]\r\nbrightness=1\r\ncontrast=2\r\n";
        File.WriteAllText(Config, original);
        var request = new GameModSettingPatchRequest(_entryId, 999999, _started,
            "config/settings.ini", "video", "brightness", "3", true);
        GameModPreviewDto preview = service.PreviewSettingPatch(request);
        Assert.Equal(original, File.ReadAllText(Config));
        Assert.Equal("[video]\r\nbrightness=3\r\ncontrast=2\r\n", preview.ProposedText);
        Assert.Throws<ArgumentException>(() => service.Apply(new(preview.PreviewId, false)));
        var applied = service.Apply(new(preview.PreviewId, true));
        Assert.Equal(preview.ProposedText, File.ReadAllText(Config));
        _alive = false;
        Assert.Equal(1, Service().RestoreExited());
        Assert.Equal(original, File.ReadAllText(Config));
    }

    [Fact]
    public void Safe_key_patch_refuses_duplicate_missing_and_multiline_values()
    {
        var service = Service();
        File.WriteAllText(Config, "[video]\nbrightness=1\nbrightness=2\n");
        var request = new GameModSettingPatchRequest(_entryId, 999999, _started,
            "config/settings.ini", "video", "brightness", "3", true);
        Assert.Throws<ArgumentException>(() => service.PreviewSettingPatch(request));
        Assert.Throws<ArgumentException>(() => service.PreviewSettingPatch(request with { Key = "../path" }));
        Assert.Throws<ArgumentException>(() => service.PreviewSettingPatch(request with { Value = "1\nother=2" }));
        Assert.Throws<ArgumentException>(() => service.PreviewSettingPatch(request with { Key = "missing" }));
        Assert.Empty(service.ListPreviews());
        Assert.Equal("[video]\nbrightness=1\nbrightness=2\n", File.ReadAllText(Config));
    }

    [Fact]
    public void Safe_key_patch_denies_online_or_unpaused_games()
    {
        var service = Service();
        var request = new GameModSettingPatchRequest(_entryId, 999999, _started,
            "config/settings.ini", "video", "brightness", "3", false);
        Assert.Throws<ArgumentException>(() => service.PreviewSettingPatch(request));
        _paused = false;
        Assert.Throws<InvalidOperationException>(() =>
            service.PreviewSettingPatch(request with { OfflineSinglePlayerConfirmed = true }));
    }

    [Fact]
    public void Json_property_patch_previews_then_applies_and_restores_a_non_skin_game_config()
    {
        string file = Path.Combine(Path.GetDirectoryName(Config)!, "options.json");
        string original = "{\"graphics\":{\"fps\":60,\"vSync\":true},\"difficulty\":\"normal\"}";
        File.WriteAllText(file, original);
        var service = Service();
        var request = new GameModSettingPatchRequest(_entryId, 999999, _started,
            "config/options.json", "graphics", "fps", "120", true);

        GameModPreviewDto preview = service.PreviewSettingPatch(request);
        Assert.Equal(original, File.ReadAllText(file)); // An AI proposal never writes.
        using (var updated = System.Text.Json.JsonDocument.Parse(preview.ProposedText))
        {
            Assert.Equal(120, updated.RootElement.GetProperty("graphics").GetProperty("fps").GetInt32());
            Assert.True(updated.RootElement.GetProperty("graphics").GetProperty("vSync").GetBoolean());
            Assert.Equal("normal", updated.RootElement.GetProperty("difficulty").GetString());
        }
        Assert.Throws<ArgumentException>(() => service.Apply(new(preview.PreviewId, false)));
        var applied = service.Apply(new(preview.PreviewId, true));
        Assert.Equal(preview.ProposedText, File.ReadAllText(file));
        _alive = false;
        Assert.Equal(1, Service().RestoreExited());
        Assert.Equal(original, File.ReadAllText(file));
        Assert.Empty(service.List());
    }

    [Fact]
    public void Json_root_string_property_can_be_changed_only_to_a_valid_quoted_json_string()
    {
        string file = Path.Combine(Path.GetDirectoryName(Config)!, "options.json");
        File.WriteAllText(file, "{\"difficulty\":\"normal\"}");
        var service = Service();
        var request = new GameModSettingPatchRequest(_entryId, 999999, _started,
            "config/options.json", "", "difficulty", "\"hard\"", true);

        GameModPreviewDto preview = service.PreviewSettingPatch(request);
        using var updated = System.Text.Json.JsonDocument.Parse(preview.ProposedText);
        Assert.Equal("hard", updated.RootElement.GetProperty("difficulty").GetString());
        Assert.Throws<ArgumentException>(() =>
            service.PreviewSettingPatch(request with { Value = "hard" })); // Not a JSON literal.
        Assert.Equal("{\"difficulty\":\"normal\"}", File.ReadAllText(file));
    }

    [Fact]
    public void Json_patch_rejects_missing_duplicate_complex_and_type_changing_properties()
    {
        string file = Path.Combine(Path.GetDirectoryName(Config)!, "options.json");
        var service = Service();
        var request = new GameModSettingPatchRequest(_entryId, 999999, _started,
            "config/options.json", "graphics", "fps", "90", true);
        File.WriteAllText(file, "{\"graphics\":{\"fps\":60,\"modes\":[1,2]}}");

        Assert.Throws<ArgumentException>(() => service.PreviewSettingPatch(request with { Key = "missing" }));
        Assert.Throws<ArgumentException>(() => service.PreviewSettingPatch(request with { Key = "modes" }));
        Assert.Throws<ArgumentException>(() => service.PreviewSettingPatch(request with { Value = "true" }));
        Assert.Throws<ArgumentException>(() => service.PreviewSettingPatch(request with { Value = "{\"fps\":120}" }));
        Assert.Throws<ArgumentException>(() => service.PreviewSettingPatch(request with { Section = "graphics..level" }));
        Assert.Throws<ArgumentException>(() => service.PreviewSettingPatch(request with { Section = "graphics.missing" }));
        File.WriteAllText(file, "{\"graphics\":{\"fps\":60,\"fps\":90}}");
        Assert.Throws<ArgumentException>(() => service.PreviewSettingPatch(request));
        File.WriteAllText(file, "{\"graphics\":{\"fps\":60},\"unrelated\":{\"a\":1,\"a\":2}}");
        Assert.Throws<ArgumentException>(() => service.PreviewSettingPatch(request));
        File.WriteAllText(file, "{\"graphics\":{\"fps\":60},\"graphics\":{\"fps\":90}}");
        Assert.Throws<ArgumentException>(() => service.PreviewSettingPatch(request));
        Assert.Empty(service.ListPreviews());
    }

    [Fact]
    public void Json_patch_requires_approved_offline_paused_managed_game()
    {
        string file = Path.Combine(Path.GetDirectoryName(Config)!, "options.json");
        File.WriteAllText(file, "{\"effects\":true}");
        var service = Service();
        var request = new GameModSettingPatchRequest(_entryId, 999999, _started,
            "config/options.json", "", "effects", "false", false);

        Assert.Throws<ArgumentException>(() => service.PreviewSettingPatch(request));
        _paused = false;
        Assert.Throws<InvalidOperationException>(() =>
            service.PreviewSettingPatch(request with { OfflineSinglePlayerConfirmed = true }));
        Assert.Equal("{\"effects\":true}", File.ReadAllText(file));
    }

    [Fact]
    public void Gameplay_json_preset_applies_multiple_real_settings_once_and_restores_exact_original()
    {
        string file = Path.Combine(Path.GetDirectoryName(Config)!, "gameplay.json");
        string original = """{"gameplay":{"enemyDamage":1.0,"staminaCost":1.5,"hardcore":false},"difficulty":"normal"}""";
        File.WriteAllText(file, original);
        var service = Service();
        var edits = new[]
        {
            new GameModSettingEdit("gameplay", "enemyDamage", "1.25"),
            new GameModSettingEdit("gameplay", "staminaCost", "0.7"),
            new GameModSettingEdit("gameplay", "hardcore", "true"),
            new GameModSettingEdit("", "difficulty", System.Text.Json.JsonSerializer.Serialize("hard"))
        };
        var request = new GameModBatchPatchRequest(_entryId, 999999, _started,
            "config/gameplay.json", edits, true);
        GameModPreviewDto preview = service.PreviewBatchSettingPatch(request);
        Assert.Equal(original, preview.OriginalText);
        Assert.Equal(original, File.ReadAllText(file)); // no writes on proposal
        using (var doc = System.Text.Json.JsonDocument.Parse(preview.ProposedText))
        {
            var gameplay = doc.RootElement.GetProperty("gameplay");
            Assert.Equal(1.25, gameplay.GetProperty("enemyDamage").GetDouble());
            Assert.Equal(0.7, gameplay.GetProperty("staminaCost").GetDouble());
            Assert.True(gameplay.GetProperty("hardcore").GetBoolean());
            Assert.Equal("hard", doc.RootElement.GetProperty("difficulty").GetString());
        }
        Assert.Single(service.ListPreviews());
        Assert.Throws<ArgumentException>(() => service.Apply(new(preview.PreviewId, false)));
        Assert.Equal(original, File.ReadAllText(file));
        GameTemporaryModDto applied = service.Apply(new(preview.PreviewId, true));
        Assert.Single(service.List());
        Assert.Equal(preview.ProposedText, File.ReadAllText(file));
        Assert.Throws<InvalidOperationException>(() => service.Apply(new(preview.PreviewId, true)));
        Assert.Equal(0, service.RestoreExited()); // original process is still alive
        _alive = false;
        Assert.Equal(1, Service().RestoreExited());
        Assert.Equal(original, File.ReadAllText(file));
        Assert.Empty(service.List());
        Assert.NotEmpty(applied.Id);
    }

    [Fact]
    public void Gameplay_ini_preset_changes_distinct_existing_keys_in_one_rollback()
    {
        string original = "[video]\nbrightness=1\n[gameplay]\nstamina=2\ndamage=5\n";
        File.WriteAllText(Config, original);
        var service = Service();
        var request = new GameModBatchPatchRequest(_entryId, 999999, _started,
            "config/settings.ini", new[]
            {
                new GameModSettingEdit("video", "brightness", "3"),
                new GameModSettingEdit("gameplay", "stamina", "1"),
                new GameModSettingEdit("gameplay", "damage", "6")
            }, true);
        GameModPreviewDto preview = service.PreviewBatchSettingPatch(request);
        Assert.Equal("[video]\nbrightness=3\n[gameplay]\nstamina=1\ndamage=6\n", preview.ProposedText);
        Assert.Equal(original, File.ReadAllText(Config));
        GameTemporaryModDto mod = service.Apply(new(preview.PreviewId, true));
        Assert.Equal(preview.ProposedText, File.ReadAllText(Config));
        Assert.True(service.Restore(new(mod.Id, true)));
        Assert.Equal(original, File.ReadAllText(Config));
        Assert.Empty(service.List());
    }

    [Fact]
    public void Gameplay_preset_refuses_partial_apply_duplicate_missing_type_changes_and_non_config_paths()
    {
        string file = Path.Combine(Path.GetDirectoryName(Config)!, "gameplay.json");
        string original = """{"combat":{"damage":1,"stamina":2,"flags":[1,2]}}""";
        File.WriteAllText(file, original);
        var service = Service();
        var edits = new[]
        {
            new GameModSettingEdit("combat", "damage", "3"),
            new GameModSettingEdit("combat", "stamina", "5")
        };
        var request = new GameModBatchPatchRequest(_entryId, 999999, _started,
            "config/gameplay.json", edits, true);
        Assert.Throws<ArgumentException>(() => service.PreviewBatchSettingPatch(
            request with { Edits = edits.Take(1).ToArray() }));
        Assert.Throws<ArgumentException>(() => service.PreviewBatchSettingPatch(
            request with { Edits = Enumerable.Range(0, 9).Select(_ => edits[0]).ToArray() }));
        Assert.Throws<ArgumentException>(() => service.PreviewBatchSettingPatch(
            request with { Edits = new[] { edits[0], edits[0] } }));
        Assert.Throws<ArgumentException>(() => service.PreviewBatchSettingPatch(
            request with { Edits = new[] { edits[0], edits[0] with { Key = "Damage" } } }));
        Assert.Throws<ArgumentException>(() => service.PreviewBatchSettingPatch(
            request with { Edits = new[] { edits[0], edits[1] with { Key = "missing" } } }));
        Assert.Throws<ArgumentException>(() => service.PreviewBatchSettingPatch(
            request with { Edits = new[] { edits[0], edits[1] with { Value = "false" } } }));
        Assert.Throws<ArgumentException>(() => service.PreviewBatchSettingPatch(
            request with { Edits = new[] { edits[0], edits[1] with { Key = "flags" } } }));
        Assert.Throws<ArgumentException>(() => service.PreviewBatchSettingPatch(
            request with { RelativePath = "config/note.txt" }));
        Assert.Throws<ArgumentException>(() => service.PreviewBatchSettingPatch(
            request with { OfflineSinglePlayerConfirmed = false }));
        _paused = false;
        Assert.Throws<InvalidOperationException>(() => service.PreviewBatchSettingPatch(request));
        Assert.Equal(original, File.ReadAllText(file));
        Assert.Empty(service.ListPreviews());
    }

    [Fact]
    public void Gameplay_preset_rejects_corrupted_json_without_changing_any_file()
    {
        string file = Path.Combine(Path.GetDirectoryName(Config)!, "gameplay.json");
        string corrupted = """{"combat":{"damage":1,"stamina":2,}}""";
        File.WriteAllText(file, corrupted);
        var request = new GameModBatchPatchRequest(_entryId, 999999, _started,
            "config/gameplay.json", new[]
            {
                new GameModSettingEdit("combat", "damage", "3"),
                new GameModSettingEdit("combat", "stamina", "5")
            }, true);
        var service = Service();
        Assert.Throws<ArgumentException>(() => service.PreviewBatchSettingPatch(request));
        Assert.Equal(corrupted, File.ReadAllText(file));
        Assert.Empty(service.ListPreviews());
    }

    [Fact]
    public void No_offline_confirmation_or_no_paused_game_never_grants_a_preview()
    {
        var service = Service();
        Assert.Throws<ArgumentException>(() => service.Preview(Proposed(offline: false)));
        _paused = false;
        Assert.Throws<InvalidOperationException>(() => service.Preview(Proposed()));
        Assert.Equal("[video]\nbrightness=1\n", File.ReadAllText(Config));
    }

    [Theory]
    [InlineData("../secret.ini")]
    [InlineData("/tmp/outside.json")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("config/../../win.ini")]
    [InlineData("config/../settings.ini")]
    [InlineData("Game.exe")]
    [InlineData("config/autorun.bat")]
    [InlineData("config/.parux-lock.ini")]
    public void Unsafe_or_executable_paths_are_refused(string path)
    {
        Assert.False(TemporaryGameModService.SafeRelativeConfig(path));
    }

    [Fact]
    public void A_changed_file_between_preview_and_apply_is_never_overwritten()
    {
        var service = Service();
        var preview = service.Preview(Proposed());
        File.WriteAllText(Config, "[video]\nbrightness=999\n");
        Assert.Throws<InvalidOperationException>(() => service.Apply(new(preview.PreviewId, true)));
        Assert.Equal("[video]\nbrightness=999\n", File.ReadAllText(Config));
        Assert.Empty(service.List());
    }

    [Fact]
    public void An_external_change_after_apply_refuses_restore_and_preserves_recovery_record()
    {
        var service = Service();
        var preview = service.Preview(Proposed());
        var applied = service.Apply(new(preview.PreviewId, true));
        File.WriteAllText(Config, "[video]\nbrightness=3\n");
        Assert.Throws<InvalidOperationException>(() => service.Restore(new(applied.Id, true)));
        Assert.Equal("[video]\nbrightness=3\n", File.ReadAllText(Config));
        Assert.Single(service.List());
    }

    [Fact]
    public void Duplicate_active_mod_on_the_same_file_is_blocked()
    {
        var service = Service();
        var applied = service.Apply(new(service.Preview(Proposed()).PreviewId, true));
        Assert.Throws<InvalidOperationException>(() => service.Preview(Proposed() with { ProposedText = "[video]\nbrightness=3\n" }));
        Assert.True(service.Restore(new(applied.Id, true)));
    }

    [Fact]
    public void An_invalid_JSON_proposal_is_rejected_before_writing()
    {
        string json = Path.Combine(Path.GetDirectoryName(Config)!, "options.json");
        File.WriteAllText(json, "{\"scale\":1}");
        var request = new GameModProposalRequest(_entryId, 999999, _started, "config/options.json",
            "{malformed", OfflineSinglePlayerConfirmed: true);
        Assert.Throws<ArgumentException>(() => Service().Preview(request));
        Assert.Equal("{\"scale\":1}", File.ReadAllText(json));
    }

    [Fact]
    public void Unknown_library_game_or_foreign_executable_cannot_be_modified()
    {
        var request = Proposed() with { ManualGameId = "unknown" };
        Assert.Throws<InvalidOperationException>(() => Service().Preview(request));
        string unrelated = Path.Combine(_root, "other.ini");
        File.WriteAllText(unrelated, "keep");
        Assert.False(TemporaryGameModService.SafeRelativeConfig("../other.ini"));
        Assert.Equal("keep", File.ReadAllText(unrelated));
    }
}
