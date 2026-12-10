using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PowerProfileServiceTests : IDisposable
{
    private const string Balanced = PowerProfileService.BalancedPlanId;
    private const string High = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
    private const string Custom = "11111111-2222-3333-4444-555555555555";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-power-" + Guid.NewGuid().ToString("N"));
    private string JournalPath => Path.Combine(_dir, "power-journal.json");

    public PowerProfileServiceTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private sealed class FakePower : IPowerPlanApi
    {
        public string Active = Balanced;
        public List<PowerPlanInfo> Plans = new() { new(Balanced, "Balanced"), new(High, "High performance") };
        public bool RejectSet, SetThrows, SilentlyIgnoreSet;
        public Func<string?>? ReadActive;
        public Action? WhileListing;
        public Func<string, bool>? WhileSetting;
        public readonly List<string> Sets = new();
        public string? GetActive() => ReadActive is null ? Active : ReadActive();
        public IReadOnlyList<PowerPlanInfo> List() { WhileListing?.Invoke(); return Plans; }
        public bool SetActive(string id)
        {
            Sets.Add(id);
            if (WhileSetting is not null) return WhileSetting(id);
            if (SetThrows) throw new InvalidOperationException("boom");
            if (RejectSet) return false;
            if (!SilentlyIgnoreSet) Active = id;
            return true;
        }
    }

    private (PowerProfileService svc, FakePower api) Make() { var api = new FakePower(); return (new PowerProfileService(api, JournalPath), api); }

    [Fact]
    public void Apply_without_consent_changes_nothing()
    {
        var (svc, api) = Make();
        var r = svc.Apply(High, consent: false);
        Assert.Equal(PowerProfileOutcome.Refused, r.Outcome);
        Assert.Empty(api.Sets);
        Assert.False(File.Exists(JournalPath));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData("{8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c}")]
    public void Apply_rejects_a_malformed_plan_id(string? id)
    {
        var (svc, api) = Make();
        Assert.Equal(PowerProfileOutcome.Refused, svc.Apply(id, true).Outcome);
        Assert.Empty(api.Sets);
    }

    [Fact]
    public void Apply_refuses_a_plan_that_does_not_exist_and_never_creates_one()
    {
        var (svc, api) = Make();
        Assert.Equal(PowerProfileOutcome.Refused, svc.Apply(Custom, true).Outcome);
        Assert.Empty(api.Sets);
    }

    [Fact]
    public void Apply_then_restore_puts_the_previous_plan_back_and_clears_the_journal()
    {
        var (svc, api) = Make();
        Assert.Equal(PowerProfileOutcome.Ok, svc.Apply(High, true).Outcome);
        Assert.Equal(High, api.Active);
        Assert.True(File.Exists(JournalPath));
        Assert.True(svc.Status().Applied);

        Assert.Equal(PowerProfileOutcome.Ok, svc.Restore().Outcome);
        Assert.Equal(Balanced, api.Active);
        Assert.False(File.Exists(JournalPath));
        Assert.False(svc.Status().Applied);
    }

    [Fact]
    public void Applying_the_already_active_plan_is_a_no_op_without_a_journal()
    {
        var (svc, api) = Make();
        Assert.Equal(PowerProfileOutcome.Ok, svc.Apply(Balanced, true).Outcome);
        Assert.Empty(api.Sets);
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void Second_apply_of_the_same_plan_is_idempotent_and_a_different_plan_needs_a_restore_first()
    {
        var (svc, api) = Make();
        api.Plans.Add(new(Custom, "Custom"));
        svc.Apply(High, true);
        int sets = api.Sets.Count;
        Assert.Equal(PowerProfileOutcome.Ok, svc.Apply(High, true).Outcome);
        Assert.Equal(sets, api.Sets.Count);
        Assert.Equal(PowerProfileOutcome.Refused, svc.Apply(Custom, true).Outcome);
        Assert.Equal(High, api.Active);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Reapply_never_reports_a_recorded_plan_as_current_without_live_evidence(bool unreadable)
    {
        var (svc, api) = Make();
        Assert.Equal(PowerProfileOutcome.Ok, svc.Apply(High, true).Outcome);
        byte[] journal = File.ReadAllBytes(JournalPath);
        api.Active = Custom;
        if (unreadable) api.ReadActive = () => null;
        api.Sets.Clear();

        Assert.Equal(unreadable ? PowerProfileOutcome.Failed : PowerProfileOutcome.Refused, svc.Apply(High, true).Outcome);
        Assert.Empty(api.Sets);
        Assert.Equal(Custom, api.Active);
        Assert.Equal(journal, File.ReadAllBytes(JournalPath));
    }

    [Fact]
    public void A_different_plan_observed_after_an_unconfirmed_apply_is_never_overwritten()
    {
        var (svc, api) = Make();
        api.WhileSetting = id =>
        {
            if (id == High) { api.Active = Custom; return false; }
            api.Active = id;
            return true;
        };

        Assert.Equal(PowerProfileOutcome.Failed, svc.Apply(High, true).Outcome);
        Assert.Equal(High, Assert.Single(api.Sets));
        Assert.Equal(Custom, api.Active);
        Assert.False(File.Exists(JournalPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_unconfirmed_apply_with_possible_live_effect_keeps_recovery_without_a_second_write(bool unreadable)
    {
        var (svc, api) = Make();
        api.WhileSetting = id => { api.Active = id; return false; };
        if (unreadable) api.ReadActive = () => api.Sets.Count == 0 ? api.Active : null;

        Assert.Equal(PowerProfileOutcome.Failed, svc.Apply(High, true).Outcome);
        Assert.Equal(High, Assert.Single(api.Sets));
        Assert.Equal(High, api.Active);
        Assert.True(File.Exists(JournalPath));

        api.WhileSetting = null;
        api.ReadActive = null;
        Assert.Equal(PowerProfileOutcome.Ok, svc.Restore().Outcome);
        Assert.Equal(Balanced, api.Active);
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void Restore_never_overrides_a_plan_the_owner_chose_meanwhile()
    {
        var (svc, api) = Make();
        api.Plans.Add(new(Custom, "Custom"));
        svc.Apply(High, true);
        api.Active = Custom;   // the owner switched plans by hand
        api.Sets.Clear();
        var r = svc.Restore();
        Assert.Equal(PowerProfileOutcome.Ok, r.Outcome);
        Assert.Empty(api.Sets);
        Assert.Equal(Custom, api.Active);
        Assert.False(File.Exists(JournalPath));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("non-GUID")]
    public void Unobservable_active_plan_never_overwrites_an_owner_choice_and_keeps_restore_evidence(string? result)
    {
        var (svc, api) = Make();
        Assert.Equal(PowerProfileOutcome.Ok, svc.Apply(High, true).Outcome);
        string saved = File.ReadAllText(JournalPath);
        api.Active = Custom;
        api.ReadActive = () => result;
        api.Sets.Clear();

        Assert.Equal(PowerProfileOutcome.Failed, svc.RecoverAfterCrash().Outcome);
        Assert.Empty(api.Sets);
        Assert.Equal(Custom, api.Active);
        Assert.Equal(saved, File.ReadAllText(JournalPath));

        api.ReadActive = null;
        Assert.Equal(PowerProfileOutcome.Ok, svc.Restore().Outcome);
        Assert.Empty(api.Sets);
        Assert.Equal(Custom, api.Active);
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void A_manual_change_during_plan_listing_wins_over_restore()
    {
        var (svc, api) = Make();
        Assert.Equal(PowerProfileOutcome.Ok, svc.Apply(High, true).Outcome);
        api.WhileListing = () => api.Active = Custom;
        api.Sets.Clear();

        Assert.Equal(PowerProfileOutcome.Ok, svc.Restore().Outcome);
        Assert.Empty(api.Sets);
        Assert.Equal(Custom, api.Active);
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void An_unknown_late_admission_read_does_not_attempt_a_write()
    {
        var (svc, api) = Make();
        Assert.Equal(PowerProfileOutcome.Ok, svc.Apply(High, true).Outcome);
        string saved = File.ReadAllText(JournalPath);
        api.WhileListing = () => api.ReadActive = () => null;
        api.Sets.Clear();

        Assert.Equal(PowerProfileOutcome.Failed, svc.Restore().Outcome);
        Assert.Empty(api.Sets);
        Assert.Equal(High, api.Active);
        Assert.Equal(saved, File.ReadAllText(JournalPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_restore_write_needs_target_readback_and_an_unconfirmed_operation_is_recoverable(bool unavailable)
    {
        var (svc, api) = Make();
        Assert.Equal(PowerProfileOutcome.Ok, svc.Apply(High, true).Outcome);
        string saved = File.ReadAllText(JournalPath);
        api.Sets.Clear();
        if (unavailable) api.ReadActive = () => api.Sets.Count == 0 ? api.Active : null;
        else api.SilentlyIgnoreSet = true;

        Assert.Equal(PowerProfileOutcome.Failed, svc.Restore().Outcome);
        Assert.Equal(Balanced, Assert.Single(api.Sets));
        Assert.Equal(saved, File.ReadAllText(JournalPath));

        api.ReadActive = null;
        api.SilentlyIgnoreSet = false;
        var restarted = new PowerProfileService(api, JournalPath);
        Assert.Equal(PowerProfileOutcome.Ok, restarted.RecoverAfterCrash().Outcome);
        Assert.Equal(Balanced, api.Active);
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void Restore_falls_back_to_balanced_when_the_previous_plan_was_deleted()
    {
        var (svc, api) = Make();
        api.Plans.Add(new(Custom, "Custom"));
        api.Active = Custom;
        svc.Apply(High, true);
        api.Plans.RemoveAll(p => p.Id == Custom);
        Assert.Equal(PowerProfileOutcome.Ok, svc.Restore().Outcome);
        Assert.Equal(Balanced, api.Active);
    }

    [Theory]
    [InlineData(false)] // Native read error before encountering the end of the inventory.
    [InlineData(true)] // Enumeration limit reached without a confirmed end.
    public void A_failed_or_incomplete_inventory_never_authorizes_balanced_fallback(bool capped)
    {
        var (svc, api) = Make();
        api.Plans.Add(new(Custom, "Custom"));
        api.Active = Custom;
        Assert.Equal(PowerProfileOutcome.Ok, svc.Apply(High, true).Outcome);
        api.Plans.RemoveAll(plan => plan.Id == Custom);
        api.WhileListing = () =>
        {
            if (capped) throw new InvalidOperationException("fixture cap before end of inventory");
            throw new System.ComponentModel.Win32Exception(5);
        };
        api.Sets.Clear();
        string saved = File.ReadAllText(JournalPath);

        Assert.Equal(PowerProfileOutcome.Failed, svc.Restore().Outcome);
        Assert.Empty(api.Sets);
        Assert.Equal(High, api.Active);
        Assert.Equal(saved, File.ReadAllText(JournalPath));

        api.WhileListing = null;
        Assert.Equal(PowerProfileOutcome.Ok, svc.Restore().Outcome);
        Assert.Equal(Balanced, Assert.Single(api.Sets));
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void Even_complete_inventory_does_not_authorize_missing_balanced_plan()
    {
        var (svc, api) = Make();
        api.Plans.Add(new(Custom, "Custom"));
        api.Active = Custom;
        Assert.Equal(PowerProfileOutcome.Ok, svc.Apply(High, true).Outcome);
        api.Plans.RemoveAll(plan => plan.Id == Custom || plan.Id == Balanced);
        api.Sets.Clear();
        string saved = File.ReadAllText(JournalPath);

        Assert.Equal(PowerProfileOutcome.Failed, svc.Restore().Outcome);
        Assert.Empty(api.Sets);
        Assert.Equal(High, api.Active);
        Assert.Equal(saved, File.ReadAllText(JournalPath));

        api.Plans.Add(new(Custom, "Custom back again"));
        Assert.Equal(PowerProfileOutcome.Ok, svc.Restore().Outcome);
        Assert.Equal(Custom, Assert.Single(api.Sets));
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void A_rejected_change_rolls_back_and_leaves_no_journal()
    {
        var (svc, api) = Make();
        api.RejectSet = true;
        var r = svc.Apply(High, true);
        Assert.Equal(PowerProfileOutcome.Failed, r.Outcome);
        Assert.Equal(Balanced, api.Active);
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void A_change_windows_silently_ignores_is_detected_by_the_verification_read()
    {
        var (svc, api) = Make();
        api.SilentlyIgnoreSet = true;
        Assert.Equal(PowerProfileOutcome.Failed, svc.Apply(High, true).Outcome);
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void An_api_failure_is_reported_not_thrown()
    {
        var (svc, api) = Make();
        api.SetThrows = true;
        Assert.Equal(PowerProfileOutcome.Failed, svc.Apply(High, true).Outcome);
    }

    [Fact]
    public void Crash_recovery_restores_from_the_journal_with_a_new_service_instance()
    {
        var (svc, api) = Make();
        svc.Apply(High, true);
        var afterCrash = new PowerProfileService(api, JournalPath);   // process restarted: only the file survived
        Assert.Equal(PowerProfileOutcome.Ok, afterCrash.RecoverAfterCrash().Outcome);
        Assert.Equal(Balanced, api.Active);
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void A_failed_restore_keeps_the_journal_so_it_is_retried()
    {
        var (svc, api) = Make();
        svc.Apply(High, true);
        api.RejectSet = true;
        Assert.Equal(PowerProfileOutcome.Failed, svc.Restore().Outcome);
        Assert.True(File.Exists(JournalPath));
        api.RejectSet = false;
        Assert.Equal(PowerProfileOutcome.Ok, svc.Restore().Outcome);
        Assert.Equal(Balanced, api.Active);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reviewing_an_unreadable_restore_point_preserves_it_and_blocks_another_apply(bool oversized)
    {
        var (svc, api) = Make();
        byte[] receipt = System.Text.Encoding.UTF8.GetBytes(oversized
            ? new string('x', (int)PowerProfileService.MaxJournalBytes + 1)
            : "{ fixture: malformed");
        File.WriteAllBytes(JournalPath, receipt);

        var status = svc.Status();
        Assert.False(status.Applied);
        Assert.True(status.RestorePending);
        Assert.False(status.RestorePointReadable);
        Assert.Contains("could not be read", status.Message);
        var dto = PowerProfileEndpoints.ToDto(status);
        Assert.True(dto.RestorePending);
        Assert.False(dto.RestorePointReadable);
        Assert.Equal(PowerProfileOutcome.Failed, svc.Apply(High, true).Outcome);
        Assert.Equal(receipt, File.ReadAllBytes(JournalPath));
        Assert.Empty(Directory.GetFiles(_dir, "*.corrupt-*"));
        Assert.Empty(api.Sets);
        Assert.Equal(PowerProfileOutcome.Failed, svc.RecoverAfterCrash().Outcome);
        Assert.Equal(receipt, File.ReadAllBytes(JournalPath));
        Assert.Empty(Directory.GetFiles(_dir, "*.corrupt-*"));
        Assert.Empty(api.Sets);

        Assert.Equal(PowerProfileOutcome.Failed, svc.Restore().Outcome);
        Assert.Equal(receipt, File.ReadAllBytes(JournalPath));
        Assert.Empty(Directory.GetFiles(_dir, "*.corrupt-*"));
        Assert.Empty(api.Sets);
        Assert.True(svc.Status().RestorePending);
    }

    [Fact]
    public void A_nonreadable_restore_path_is_not_absent_or_malformed_and_is_not_moved()
    {
        var (svc, api) = Make();
        Directory.CreateDirectory(JournalPath);
        Assert.True(svc.Status().RestorePending);
        Assert.False(svc.Status().RestorePointReadable);
        Assert.Equal(PowerProfileOutcome.Failed, svc.Apply(High, true).Outcome);
        Assert.Equal(PowerProfileOutcome.Failed, svc.Restore().Outcome);
        Assert.True(Directory.Exists(JournalPath));
        Assert.Empty(Directory.GetFiles(_dir, "*.corrupt-*"));
        Assert.Empty(api.Sets);
    }

    [Fact]
    public void A_replacement_malformed_receipt_is_not_moved_when_the_owner_retries_restore()
    {
        var (svc, api) = Make();
        File.WriteAllText(JournalPath, "{ fixture: earlier receipt");
        Assert.False(svc.Status().RestorePointReadable);
        string previous = JournalPath + ".fixture";
        File.Move(JournalPath, previous);
        const string replacement = "{ fixture: replacement receipt";
        File.WriteAllText(JournalPath, replacement);

        Assert.Equal(PowerProfileOutcome.Failed, svc.Restore().Outcome);
        Assert.Equal(replacement, File.ReadAllText(JournalPath));
        Assert.Equal("{ fixture: earlier receipt", File.ReadAllText(previous));
        Assert.Empty(Directory.GetFiles(_dir, "*.corrupt-*"));
        Assert.Empty(api.Sets);
    }

    [Fact]
    public void A_journal_with_an_invalid_plan_id_is_rejected_without_moving_it()
    {
        var (svc, api) = Make();
        const string receipt = """
            {"PreviousPlanId":"x","AppliedPlanId":"y","AppliedUtc":"2026-01-01T00:00:00Z"}
            """;
        File.WriteAllText(JournalPath, receipt);
        Assert.Equal(PowerProfileOutcome.Failed, svc.Restore().Outcome);
        Assert.Equal(receipt, File.ReadAllText(JournalPath));
        Assert.Empty(api.Sets);
    }

    [Fact]
    public void Restore_with_nothing_applied_is_a_harmless_no_op()
    {
        var (svc, api) = Make();
        Assert.Equal(PowerProfileOutcome.Ok, svc.Restore().Outcome);
        Assert.Empty(api.Sets);
    }

    [Fact]
    public void Status_lists_the_existing_plans_and_reports_the_active_one()
    {
        var (svc, _) = Make();
        var s = svc.Status();
        Assert.Equal(Balanced, s.ActivePlanId);
        Assert.Equal(2, s.Available.Count);
        Assert.False(s.Applied);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("possibly unreadable active plan", null)]
    [InlineData(Custom, Custom)]
    public void Status_keeps_pending_restore_distinct_from_a_positively_active_console_plan(string? input, string? expected)
    {
        var (svc, api) = Make();
        Assert.Equal(PowerProfileOutcome.Ok, svc.Apply(High, true).Outcome);
        Assert.True(svc.Status().Applied);
        string saved = File.ReadAllText(JournalPath);
        api.ReadActive = () => input;
        api.Sets.Clear();

        var status = svc.Status();
        Assert.False(status.Applied);
        Assert.True(status.RestorePending);
        Assert.Equal(expected, status.ActivePlanId);
        Assert.Equal(High, status.AppliedPlanId);
        Assert.Contains(expected is null ? "unknown" : "different", status.Message);
        Assert.Empty(api.Sets);
        Assert.Equal(saved, File.ReadAllText(JournalPath));
    }

    [Fact]
    public void Dto_mapping_keeps_ids_and_names()
    {
        var (svc, _) = Make();
        var dto = PowerProfileEndpoints.ToDto(svc.Status());
        Assert.Contains(dto.Available, p => p.Id == High && p.Name == "High performance");
    }
}
