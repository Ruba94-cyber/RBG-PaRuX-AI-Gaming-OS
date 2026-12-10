using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameBarSuppressionServiceTests : IDisposable
{
    private static readonly GameBarValueId Nexus = GameBarSuppressionPolicy.Targets[0];
    private static readonly GameBarValueId Startup = GameBarSuppressionPolicy.Targets[1];
    private static readonly GameBarValueId Dvr = GameBarSuppressionPolicy.Targets[2];
    private static readonly GameBarValueId Capture = GameBarSuppressionPolicy.Targets[3];
    private static readonly GameBarValueId GameMode = new(GameBarSuppressionPolicy.GameBarKey, "AutoGameModeEnabled");

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-gamebar-" + Guid.NewGuid().ToString("N"));
    private string JournalPath => Path.Combine(_dir, "gamebar-journal.json");

    public GameBarSuppressionServiceTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private sealed class FakeRegistry : IGameBarRegistry
    {
        public readonly Dictionary<GameBarValueId, GameBarRegState> Values = new();
        public readonly List<string> Calls = new();
        public bool RejectWrites;
        public Func<GameBarValueId, int, bool>? RejectWrite;
        public GameBarValueId? Unreadable;
        public Func<GameBarValueId, GameBarRegState?>? Observe;

        public GameBarRegState Read(GameBarValueId id) => id == Unreadable
            ? throw new UnauthorizedAccessException()
            : Observe?.Invoke(id) ?? (Values.TryGetValue(id, out var s) ? s : GameBarRegState.Absent);

        public void WriteDword(GameBarValueId id, int value)
        {
            Calls.Add("set " + id.Name + "=" + value);
            if (RejectWrites || RejectWrite?.Invoke(id, value) == true) throw new UnauthorizedAccessException();
            Values[id] = new GameBarRegState(true, value);
        }

        public void Delete(GameBarValueId id) { Calls.Add("del " + id.Name); Values.Remove(id); }
    }

    private (GameBarSuppressionService svc, FakeRegistry reg) Make()
    {
        var reg = new FakeRegistry();
        reg.Values[Nexus] = new(true, 1);
        reg.Values[Dvr] = new(true, 1);
        reg.Values[Capture] = new(true, 1);
        // ShowStartupPanel is absent, AutoGameModeEnabled must never be touched.
        reg.Values[GameMode] = new(true, 1);
        return (new GameBarSuppressionService(reg, JournalPath), reg);
    }

    // ---- pure policy ----

    [Fact]
    public void Plan_writes_only_absent_or_nonzero_dword_values_and_records_the_exact_prior()
    {
        var state = new Dictionary<GameBarValueId, GameBarRegState>
        {
            [Nexus] = new(true, 1), [Startup] = GameBarRegState.Absent, [Dvr] = new(true, 0), [Capture] = new(true, null),
        };
        var plan = GameBarSuppressionPolicy.PlanApply(id => state[id], Array.Empty<GameBarJournalValue>());
        Assert.Equal(GameBarPlanKind.Write, plan[0].Kind); Assert.Equal(1, plan[0].Prior);
        Assert.Equal(GameBarPlanKind.Write, plan[1].Kind); Assert.Null(plan[1].Prior);
        Assert.Equal(GameBarPlanKind.SkipAlreadyOff, plan[2].Kind);
        Assert.Equal(GameBarPlanKind.SkipOtherType, plan[3].Kind);
    }

    [Fact]
    public void Plan_never_targets_game_mode_or_hklm_values()
    {
        Assert.False(GameBarSuppressionPolicy.IsTarget(GameMode));
        Assert.False(GameBarSuppressionPolicy.IsTarget(new GameBarValueId(@"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR")));
        Assert.Equal(4, GameBarSuppressionPolicy.Targets.Count);
    }

    [Fact]
    public void Restore_plan_leaves_values_that_no_longer_read_zero()
    {
        var vals = new[] { new GameBarJournalValue(Nexus.SubKey, Nexus.Name, 1), new GameBarJournalValue(Dvr.SubKey, Dvr.Name, 1), new GameBarJournalValue(Capture.SubKey, Capture.Name, 1) };
        var state = new Dictionary<GameBarValueId, GameBarRegState> { [Nexus] = new(true, 0), [Dvr] = new(true, 1), [Capture] = GameBarRegState.Absent };
        var plan = GameBarSuppressionPolicy.PlanRestore(vals, id => state[id]);
        Assert.Equal(GameBarRestoreKind.Restore, plan[0].Kind);
        Assert.Equal(GameBarRestoreKind.LeaveUserChange, plan[1].Kind);
        Assert.Equal(GameBarRestoreKind.AlreadyGone, plan[2].Kind);
    }

    // ---- service + adapter ----

    [Fact]
    public void Apply_without_consent_changes_nothing()
    {
        var (svc, reg) = Make();
        Assert.Equal(GameBarOutcome.Refused, svc.Apply(false, false).Outcome);
        Assert.Empty(reg.Calls);
        Assert.False(File.Exists(JournalPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Apply_never_replaces_or_quarantines_an_unreadable_restore_point(bool permanent)
    {
        var (svc, reg) = Make();
        // Keep values on as well as a damaged receipt: without the guard,
        // Apply would turn them off and claim ownership using a new baseline.
        byte[] receipt = """{"Permanent":false,"Values":[null]}"""u8.ToArray();
        File.WriteAllBytes(JournalPath, receipt);

        Assert.Equal(GameBarOutcome.Refused, svc.Apply(true, permanent).Outcome);

        Assert.Empty(reg.Calls);
        Assert.True(File.Exists(JournalPath));
        Assert.Equal(receipt, File.ReadAllBytes(JournalPath));
        Assert.Single(Directory.GetFiles(_dir));
        Assert.False(svc.Status().RestorePointReadable);
    }

    [Fact]
    public void Apply_does_not_confirm_a_write_when_readback_is_unreadable()
    {
        var (svc, reg) = Make();
        reg.Observe = id => id == Nexus && reg.Calls.Count > 0
            ? new GameBarRegState(true, 0, Readable: false) : null;

        Assert.Equal(GameBarOutcome.Failed, svc.Apply(true, false).Outcome);

        Assert.Equal(new[] { "set " + Nexus.Name + "=0" }, reg.Calls);
        Assert.True(File.Exists(JournalPath));
        reg.Observe = null;
        Assert.Equal(GameBarOutcome.Ok, svc.RecoverAfterCrash().Outcome);
        Assert.Equal(1, reg.Values[Nexus].Dword);
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void Status_does_not_count_an_unreadable_target_as_confirmed_off()
    {
        var (svc, reg) = Make();
        Assert.Equal(GameBarOutcome.Ok, svc.Apply(true, false).Outcome);
        int writes = reg.Calls.Count;
        byte[] receipt = File.ReadAllBytes(JournalPath);
        reg.Observe = id => id == Nexus ? new GameBarRegState(true, 0, Readable: false) : null;

        var state = svc.Status();

        Assert.Equal(GameBarBlockReadback.SettingsMismatch, Readback(state));
        Assert.Null(state.Targets[0].Value);
        Assert.Equal(writes, reg.Calls.Count);
        Assert.Equal(receipt, File.ReadAllBytes(JournalPath));
    }

    [Fact]
    public void Apply_sets_only_the_three_needed_values_to_zero_and_leaves_game_mode_alone()
    {
        var (svc, reg) = Make();
        Assert.Equal(GameBarOutcome.Ok, svc.Apply(true, false).Outcome);
        Assert.Equal(0, reg.Values[Nexus].Dword);
        Assert.Equal(0, reg.Values[Startup].Dword);
        Assert.Equal(0, reg.Values[Dvr].Dword);
        Assert.Equal(0, reg.Values[Capture].Dword);
        Assert.Equal(1, reg.Values[GameMode].Dword);
        Assert.DoesNotContain(reg.Calls, c => c.Contains("AutoGameMode"));
        Assert.True(File.Exists(JournalPath));
        Assert.True(svc.Status().Applied);
    }

    [Fact]
    public void Restore_puts_back_exact_prior_values_including_absence()
    {
        var (svc, reg) = Make();
        svc.Apply(true, false);
        Assert.Equal(GameBarOutcome.Ok, svc.Restore().Outcome);
        Assert.Equal(1, reg.Values[Nexus].Dword);
        Assert.False(reg.Values.ContainsKey(Startup));   // was absent, absent again
        Assert.Equal(1, reg.Values[Dvr].Dword);
        Assert.Equal(1, reg.Values[Capture].Dword);
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void Values_already_off_are_not_journaled_and_not_changed_by_restore()
    {
        var (svc, reg) = Make();
        reg.Values[Nexus] = new(true, 0);
        svc.Apply(true, false);
        Assert.DoesNotContain(reg.Calls, c => c == "set UseNexusForGameBarEnabled=0");
        svc.Restore();
        Assert.Equal(0, reg.Values[Nexus].Dword);   // the owner had it off before, it stays off
    }

    [Fact]
    public void Nothing_to_change_creates_no_journal()
    {
        var (svc, reg) = Make();
        foreach (var t in GameBarSuppressionPolicy.Targets) reg.Values[t] = new(true, 0);
        Assert.Equal(GameBarOutcome.Ok, svc.Apply(true, false).Outcome);
        Assert.Empty(reg.Calls);
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void Value_changed_by_the_owner_meanwhile_is_left_alone_on_restore()
    {
        var (svc, reg) = Make();
        svc.Apply(true, false);
        reg.Values[Nexus] = new(true, 1);   // the owner re-enabled the controller button in Windows Settings
        reg.Values.Remove(Dvr);              // and something else removed another value
        var r = svc.Restore();
        Assert.Equal(GameBarOutcome.Ok, r.Outcome);
        Assert.Equal(1, reg.Values[Nexus].Dword);
        Assert.False(reg.Values.ContainsKey(Dvr));
        Assert.Equal(1, reg.Values[Capture].Dword);   // untouched ones are still restored
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void Crash_recovery_with_a_new_service_instance_restores_from_the_journal()
    {
        var (svc, reg) = Make();
        svc.Apply(true, false);
        var afterCrash = new GameBarSuppressionService(reg, JournalPath);   // new process, same journal file
        Assert.True(afterCrash.Status().Applied);
        Assert.Equal(GameBarOutcome.Ok, afterCrash.RecoverAfterCrash().Outcome);
        Assert.Equal(1, reg.Values[Nexus].Dword);
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void Crash_recovery_does_not_override_a_value_the_owner_changed_after_the_crash()
    {
        var (svc, reg) = Make();
        svc.Apply(true, false);
        reg.Values[Capture] = new(true, 1);
        new GameBarSuppressionService(reg, JournalPath).RecoverAfterCrash();
        Assert.Equal(1, reg.Values[Capture].Dword);
        Assert.DoesNotContain(reg.Calls.Skip(4), c => c == "set AppCaptureEnabled=1");
    }

    [Fact]
    public void Permanent_block_survives_automatic_restore_and_is_released_only_explicitly()
    {
        var (svc, reg) = Make();
        svc.Apply(true, permanent: true);
        Assert.True(svc.Status().Permanent);
        svc.Restore();
        new GameBarSuppressionService(reg, JournalPath).RecoverAfterCrash();
        Assert.Equal(0, reg.Values[Nexus].Dword);
        Assert.True(File.Exists(JournalPath));
        Assert.Equal(GameBarOutcome.Ok, svc.Restore(includePermanent: true).Outcome);
        Assert.Equal(1, reg.Values[Nexus].Dword);
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void Second_apply_is_idempotent_and_can_upgrade_to_permanent()
    {
        var (svc, reg) = Make();
        svc.Apply(true, false);
        int calls = reg.Calls.Count;
        Assert.Equal(GameBarOutcome.Ok, svc.Apply(true, true).Outcome);
        Assert.Equal(calls, reg.Calls.Count);
        Assert.True(svc.Status().Permanent);
    }

    [Fact]
    public void Non_dword_value_is_never_touched()
    {
        var (svc, reg) = Make();
        reg.Values[Startup] = new(true, null);
        svc.Apply(true, false);
        Assert.DoesNotContain(reg.Calls, c => c.Contains("ShowStartupPanel"));
        svc.Restore();
        Assert.DoesNotContain(reg.Calls, c => c.Contains("ShowStartupPanel"));
    }

    [Fact]
    public void Rejected_write_rolls_back_and_leaves_no_restore_point()
    {
        var (svc, reg) = Make();
        reg.RejectWrites = true;
        var r = svc.Apply(true, false);
        Assert.Equal(GameBarOutcome.Failed, r.Outcome);
        Assert.Equal(1, reg.Values[Nexus].Dword);
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void Failed_apply_keeps_only_pending_compensation_and_does_not_promote_a_failed_permanent_request()
    {
        var (svc, reg) = Make();
        reg.RejectWrite = (id, value) => (id == Startup && value == 0) || (id == Nexus && value == 1);

        var failed = svc.Apply(consent: true, permanent: true);

        Assert.Equal(GameBarOutcome.Failed, failed.Outcome);
        Assert.Equal(0, reg.Values[Nexus].Dword);
        Assert.Equal(1, reg.Values[Dvr].Dword);
        Assert.True(File.Exists(JournalPath));
        var pending = JsonSerializer.Deserialize<GameBarJournal>(File.ReadAllText(JournalPath));
        Assert.NotNull(pending);
        Assert.False(pending!.Permanent);
        Assert.Equal(Nexus, Assert.Single(pending.Values).Id);

        reg.RejectWrite = null;
        reg.Values[Dvr] = new GameBarRegState(true, 0); // Later user choice on a never-attempted value.
        Assert.Equal(GameBarOutcome.Ok, new GameBarSuppressionService(reg, JournalPath).RecoverAfterCrash().Outcome);
        Assert.Equal(1, reg.Values[Nexus].Dword);
        Assert.Equal(0, reg.Values[Dvr].Dword);
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void Restore_keeps_unreadable_values_until_a_later_exact_read_allows_compensation()
    {
        var (svc, reg) = Make();
        Assert.Equal(GameBarOutcome.Ok, svc.Apply(consent: true, permanent: false).Outcome);
        reg.Unreadable = Nexus;
        int previousWrites = reg.Calls.Count;

        Assert.Equal(GameBarOutcome.Failed, svc.Restore().Outcome);

        Assert.Equal(0, reg.Values[Nexus].Dword);
        Assert.DoesNotContain(reg.Calls.Skip(previousWrites), c => c.Contains(Nexus.Name, StringComparison.Ordinal));
        var pending = JsonSerializer.Deserialize<GameBarJournal>(File.ReadAllText(JournalPath));
        Assert.NotNull(pending);
        Assert.Equal(Nexus, Assert.Single(pending!.Values).Id);

        reg.Unreadable = null;
        Assert.Equal(GameBarOutcome.Ok, new GameBarSuppressionService(reg, JournalPath).RecoverAfterCrash().Outcome);
        Assert.Equal(1, reg.Values[Nexus].Dword);
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void Status_distinguishes_the_recorded_block_from_all_current_values_matching()
    {
        var (svc, reg) = Make();
        Assert.Equal(GameBarBlockReadback.NoVerifiedBlock, Readback(svc.Status()));
        Assert.Empty(reg.Calls);
        Assert.Equal(GameBarOutcome.Ok, svc.Apply(true, false).Outcome);
        int writes = reg.Calls.Count;
        var verified = svc.Status();
        Assert.True(verified.Applied);
        Assert.True(verified.CurrentValuesMatch);
        Assert.Equal(GameBarBlockReadback.SettingsMatch, Readback(verified));

        // A later owner change makes the status unverified but does not
        // change the recorded restore point or cause another write.
        byte[] receipt = File.ReadAllBytes(JournalPath);
        reg.Values[Nexus] = new GameBarRegState(true, 1);
        var changed = svc.Status();
        Assert.True(changed.Applied);
        Assert.False(changed.CurrentValuesMatch);
        Assert.Equal(GameBarBlockReadback.SettingsMismatch, Readback(changed));
        Assert.Equal(writes, reg.Calls.Count);
        Assert.Equal(receipt, File.ReadAllBytes(JournalPath));
    }

    [Fact]
    public void Reading_status_never_moves_a_damaged_restore_point_or_changes_settings()
    {
        var (svc, reg) = Make();
        byte[] unreadable = "synthetic invalid journal"u8.ToArray();
        File.WriteAllBytes(JournalPath, unreadable);

        var state = svc.Status();

        Assert.False(state.RestorePointReadable);
        Assert.False(state.CurrentValuesMatch);
        Assert.Equal(GameBarBlockReadback.RestorePointUnreadable, Readback(state));
        Assert.Equal(unreadable, File.ReadAllBytes(JournalPath));
        Assert.Empty(Directory.GetFiles(_dir, "*.corrupt-*"));
        Assert.Empty(reg.Calls);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"applied":true,"restorePointReadable":true,"currentValuesMatch":"true"}""")]
    [InlineData("""{"applied":false,"restorePointReadable":true,"currentValuesMatch":true}""")]
    [InlineData("""{"applied":true,"Applied":false,"restorePointReadable":true,"currentValuesMatch":true}""")]
    public void Older_malformed_or_contradictory_status_is_not_presented_as_live_settings(string status)
    {
        using JsonDocument document = JsonDocument.Parse(status);
        Assert.Equal(GameBarBlockReadback.Unavailable, GameBarBlockReadbackPolicy.Read(document.RootElement));
    }

    private static GameBarBlockReadback Readback(GameBarStatus status) =>
        GameBarBlockReadbackPolicy.Read(JsonSerializer.SerializeToElement(status, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    [Fact]
    public void Corrupt_or_foreign_journal_is_set_aside_and_never_writes_outside_the_whitelist()
    {
        var (svc, reg) = Make();
        File.WriteAllText(JournalPath, "{\"Permanent\":false,\"AppliedUtc\":\"2026-01-01T00:00:00Z\",\"Values\":[{\"SubKey\":\"SOFTWARE\\\\Evil\",\"Name\":\"X\",\"Prior\":5}]}");
        Assert.Equal(GameBarOutcome.Ok, svc.Restore().Outcome);
        Assert.Empty(reg.Calls);
        Assert.False(File.Exists(JournalPath));
        Assert.NotEmpty(Directory.GetFiles(_dir, "*.corrupt-*"));
    }

    [Fact]
    public void Earlier_default_writer_shape_with_explicit_null_prior_is_still_restorable()
    {
        var (svc, reg) = Make();
        reg.Values[Startup] = new GameBarRegState(true, 0);
        // Default serialization from the pre-validation record wrote false and null,
        // along with the computed Id property. A nullable prior is not an omitted prior.
        string receipt = JsonSerializer.Serialize(new
        {
            Permanent = false,
            AppliedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Values = new[] { new { Startup.SubKey, Startup.Name, Prior = (int?)null, Id = Startup } }
        });
        File.WriteAllText(JournalPath, receipt);
        Assert.True(svc.Status().RestorePointReadable);
        Assert.Equal(GameBarOutcome.Ok, svc.RecoverAfterCrash().Outcome);
        Assert.Equal(new[] { "del " + Startup.Name }, reg.Calls);
        Assert.False(reg.Values.ContainsKey(Startup));
        Assert.False(File.Exists(JournalPath));
    }

    [Theory]
    [InlineData("utf8")]
    [InlineData("utf8-bom")]
    [InlineData("utf16-le")]
    [InlineData("utf16-be")]
    [InlineData("utf32-le")]
    public void The_receipt_limit_counts_opened_bytes_including_any_bom(string kind)
    {
        var (svc, reg) = Make();
        const int cap = (int)GameBarSuppressionService.MaxJournalBytes;
        System.Text.Encoding encoding = kind switch
        {
            "utf8-bom" => new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            "utf16-le" => System.Text.Encoding.Unicode,
            "utf16-be" => System.Text.Encoding.BigEndianUnicode,
            "utf32-le" => System.Text.Encoding.UTF32,
            _ => new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
        };
        var journal = new GameBarJournal(false, DateTime.UnixEpoch, new()
        {
            new(Startup.SubKey, Startup.Name, null)
        });
        string json = JsonSerializer.Serialize(journal);
        byte[] bom = encoding.GetPreamble();
        int width = encoding.GetByteCount(" ");
        string atLimit = json.PadRight(json.Length + (cap - bom.Length - encoding.GetByteCount(json)) / width);
        byte[] exact = bom.Concat(encoding.GetBytes(atLimit)).ToArray();
        Assert.Equal(cap, exact.Length);

        reg.Values[Startup] = new GameBarRegState(true, 0);
        File.WriteAllBytes(JournalPath, exact);
        Assert.True(svc.Status().RestorePointReadable);
        Assert.Empty(reg.Calls);
        Assert.Equal(GameBarOutcome.Ok, svc.RecoverAfterCrash().Outcome);
        Assert.Equal(new[] { "del " + Startup.Name }, reg.Calls);
        Assert.False(File.Exists(JournalPath));

        reg.Calls.Clear();
        reg.Values[Startup] = new GameBarRegState(true, 0);
        byte[] over = bom.Concat(encoding.GetBytes(atLimit + " ")).ToArray();
        Assert.Equal(cap + width, over.Length);
        File.WriteAllBytes(JournalPath, over);
        Assert.Equal(GameBarBlockReadback.RestorePointUnreadable, Readback(svc.Status()));
        Assert.Equal(over, File.ReadAllBytes(JournalPath));
        Assert.Empty(reg.Calls);
        Assert.Equal(GameBarOutcome.Ok, svc.RecoverAfterCrash().Outcome); // quarantine only
        Assert.Empty(reg.Calls);
        Assert.Equal(0, reg.Values[Startup].Dword);
        Assert.Single(Directory.GetFiles(_dir, "*.corrupt-*"));
    }

    [Theory]
    [InlineData("missing-prior")]
    [InlineData("missing-permanence")]
    [InlineData("null-entry")]
    [InlineData("duplicate-prior")]
    [InlineData("duplicate-value")]
    public void Malformed_restore_point_is_not_an_authority_for_changes(string malformed)
    {
        var (svc, reg) = Make();
        reg.Values[Nexus] = new GameBarRegState(true, 0);
        string subKey = JsonSerializer.Serialize(Nexus.SubKey);
        string aliasKey = JsonSerializer.Serialize(Nexus.SubKey.ToLowerInvariant());
        string name = JsonSerializer.Serialize(Nexus.Name);
        string row = $$"""{"SubKey":{{subKey}},"Name":{{name}},"Prior":1}""";
        string values = malformed switch
        {
            "missing-prior" => $$"""[{"SubKey":{{subKey}},"Name":{{name}}}]""",
            "null-entry" => "[null]",
            "duplicate-prior" => $$"""[{"SubKey":{{subKey}},"Name":{{name}},"Prior":1,"Prior":null}]""",
            "duplicate-value" => $$"""[{{row}},{"SubKey":{{aliasKey}},"Name":{{name}},"Prior":null}]""",
            _ => $$"""[{{row}}]"""
        };
        const string applied = """
            "AppliedUtc":"2026-01-01T00:00:00Z"
            """;
        string permanent = malformed == "missing-permanence" ? "" : "\"Permanent\":false,";
        string receipt = "{" + permanent + applied + ",\"Values\":" + values + "}";
        File.WriteAllText(JournalPath, receipt);

        var status = svc.Status();
        Assert.Equal(GameBarBlockReadback.RestorePointUnreadable, Readback(status));
        Assert.False(status.Applied);
        Assert.Equal(receipt, File.ReadAllText(JournalPath));
        Assert.Empty(Directory.GetFiles(_dir, "*.corrupt-*"));
        Assert.Empty(reg.Calls);

        Assert.Equal(GameBarOutcome.Ok, svc.RecoverAfterCrash().Outcome); // quarantine only; no registry compensation
        Assert.Empty(reg.Calls);
        Assert.Equal(0, reg.Values[Nexus].Dword);
        Assert.False(File.Exists(JournalPath));
        Assert.Single(Directory.GetFiles(_dir, "*.corrupt-*"));
    }

    [Fact]
    public void Adapter_rejects_values_outside_the_whitelist()
    {
        var adapter = new WindowsGameBarRegistry();
        Assert.Throws<InvalidOperationException>(() => adapter.WriteDword(GameMode, 0));
        Assert.Throws<InvalidOperationException>(() => adapter.Delete(new GameBarValueId(@"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR")));
    }
}
