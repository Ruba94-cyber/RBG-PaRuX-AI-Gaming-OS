using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameSaveHookPresenterTests
{
    private static GameSaveRestorePlanDto Plan(params (string Name, string Action)[] items) =>
        new("id", true, "ok", items.Select(i => new GameSaveRestoreItemDto(i.Name, 10, i.Action)).ToList());

    private static GameSaveRestorePlanDto? CaptureReview(GameSaveRestorePlanDto plan, string expectedId)
    {
        var method = typeof(GameSaveHookPresenter).GetMethod("CaptureRestoreReview");
        Assert.NotNull(method);
        return (GameSaveRestorePlanDto?)method.Invoke(null, new object[] { plan, expectedId });
    }

    [Fact]
    public void Complete_exact_noop_preview_keeps_its_snapshot_without_leading_to_any_write()
    {
        var rows = new[] { new GameSaveRestoreItemDto("one folder/slot.dat", 0, "unchanged") };
        var plan = new GameSaveRestorePlanDto("exact", true, "ok", rows) { ReviewedFingerprint = new('a', 64) };
        var reviewed = Assert.IsType<GameSaveRestorePlanDto>(CaptureReview(plan, "exact"));
        rows[0] = new("other.dat", 5, "overwrite");
        var summary = GameSaveHookPresenter.Summarize(reviewed);
        Assert.Equal((0, 0, 1), (summary.Create, summary.Overwrite, summary.Unchanged));
        Assert.Equal("one folder/slot.dat", Assert.Single(reviewed.Items).Name);
        Assert.Equal(plan.ReviewedFingerprint, reviewed.ReviewedFingerprint);
    }

    [Theory]
    [InlineData("foreign-id")]
    [InlineData("missing-fingerprint")]
    [InlineData("noncanonical-fingerprint")]
    [InlineData("empty-items")]
    [InlineData("unknown")]
    [InlineData("duplicate")]
    [InlineData("unsafe-label")]
    [InlineData("negative-size")]
    [InlineData("oversized-total")]
    [InlineData("overlong-name")]
    [InlineData("null-row")]
    [InlineData("too-many")]
    public void Ambiguous_or_incomplete_restore_review_can_never_claim_that_the_folder_matches(string scenario)
    {
        var plan = Plan(("slot.dat", "unchanged")) with { ReviewedFingerprint = new('a', 64) };
        var changed = scenario switch
        {
            "foreign-id" => plan with { Id = "foreign" },
            "missing-fingerprint" => plan with { ReviewedFingerprint = null },
            "noncanonical-fingerprint" => plan with { ReviewedFingerprint = new('A', 64) },
            "empty-items" => plan with { Items = [] },
            "unknown" => plan with { Items = [new("save/slot.dat", 0, "unconfirmed")] },
            "duplicate" => plan with { Items = [new("slot.dat", 0, "unchanged"), new("sLoT.dat", 0, "overwrite")] },
            "unsafe-label" => plan with { Items = [new("slot.dat\n+ other.dat", 0, "unchanged")] },
            "negative-size" => plan with { Items = [new("slot.dat", -1, "unchanged")] },
            "oversized-total" => plan with { Items = [new("one.dat", 512L * 1024 * 1024, "unchanged"), new("two.dat", 1, "unchanged")] },
            "overlong-name" => plan with { Items = [new(new string('x', 513), 0, "unchanged")] },
            "null-row" => plan with { Items = [null!] },
            _ => plan with { Items = Enumerable.Range(1, 513).Select(i => new GameSaveRestoreItemDto(i + ".dat", 0, "unchanged")).ToArray() }
        };
        Assert.Null(CaptureReview(changed, "id"));
    }

    [Fact]
    public void Exact_preview_admission_precedes_noop_confirmation_and_any_existing_restore_dispatch()
    {
        const string relative = "src/PaRuX.App/Views/GameSaveBackupPanel.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative))) directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, relative));
        int begin = view.IndexOf("private async Task RestoreAsync(", StringComparison.Ordinal);
        int end = view.IndexOf("private async Task VerifyAsync(", begin, StringComparison.Ordinal);
        string restore = view[begin..end];
        int gate = restore.IndexOf("GameSaveHookPresenter.CaptureRestoreReview(plan.Value, id)", StringComparison.Ordinal);
        int noop = restore.IndexOf("The folder already matches this backup.", StringComparison.Ordinal);
        int confirmation = restore.IndexOf("GameSaveHookPresenter.ConfirmationText(review, Italian)", StringComparison.Ordinal);
        int dispatch = restore.IndexOf("RestoreGameSaveAsync(id, target, review.ReviewedFingerprint!", StringComparison.Ordinal);
        Assert.True(gate >= 0 && noop > gate && confirmation > noop && dispatch > confirmation);
        Assert.Contains("await confirmation.ShowAsync() != ContentDialogResult.Primary", restore[confirmation..dispatch]);
    }

    [Fact]
    public void Confirmation_states_the_counts_and_the_safety_guarantees()
    {
        var plan = Plan(("a.sav", "create"), ("b.sav", "overwrite"), ("c.sav", "overwrite"), ("d.sav", "unchanged"));

        string text = GameSaveHookPresenter.ConfirmationText(plan, false);

        Assert.Contains("1 new files, 2 replaced, 1 already identical", text);
        Assert.Contains("automatically saves a copy", text);
        Assert.Contains("never deleted", text);
        Assert.Contains("SHA-256", text);
        Assert.Contains("+ a.sav", text);
        Assert.Contains("~ b.sav", text);
        Assert.DoesNotContain("d.sav", text);   // unchanged files are not listed
    }

    [Fact]
    public void Confirmation_preview_is_bounded()
    {
        var plan = Plan(Enumerable.Range(0, 30).Select(i => ($"f{i}.sav", "create")).ToArray());

        string text = GameSaveHookPresenter.ConfirmationText(plan, false);

        Assert.Equal(GameSaveHookPresenter.PreviewNames, text.Split('\n').Count(l => l.StartsWith("+ ", StringComparison.Ordinal)));
        Assert.EndsWith("…", text);
    }

    [Fact]
    public void Restore_outcome_never_claims_success_for_a_failed_restore()
    {
        var failed = new GameSaveRestoreResultDto("id", false, "hash mismatch", 0, null);
        var ok = new GameSaveRestoreResultDto("id", true, "done", 3, "pre-1");
        var okEmpty = new GameSaveRestoreResultDto("id", true, "done", 3, null);

        Assert.StartsWith("Restore failed: hash mismatch", GameSaveHookPresenter.RestoreOutcome(failed, false));
        Assert.DoesNotContain("Restored", GameSaveHookPresenter.RestoreOutcome(failed, false));
        Assert.Contains("Restored 3 files and verified them", GameSaveHookPresenter.RestoreOutcome(ok, false));
        Assert.Contains("copy of the previous files", GameSaveHookPresenter.RestoreOutcome(ok, false));
        Assert.Contains("No pre-restore copy was needed", GameSaveHookPresenter.RestoreOutcome(okEmpty, false));
        Assert.Contains("Ripristinati 3 file", GameSaveHookPresenter.RestoreOutcome(ok, true));
    }

    [Theory]
    [InlineData(false, "2 files were written", "Check the target folder", "pre-restore backup", "left as they were")]
    [InlineData(true, "Scritti 2 file", "Controlla la cartella", "copia preventiva", "lasciati come prima")]
    public void Restore_partial_failure_does_not_claim_rollback(bool italian, string count, string review,
        string backup, string unsupportedClaim)
    {
        var result = new GameSaveRestoreResultDto("id", false, "Save changed", 2, "pre-1");
        string text = GameSaveHookPresenter.RestoreOutcome(result, italian);
        Assert.Contains("Save changed", text);
        Assert.Contains(count, text);
        Assert.Contains(review, text);
        Assert.Contains(backup, text);
        Assert.DoesNotContain(unsupportedClaim, text);
        Assert.DoesNotContain(backup, GameSaveHookPresenter.RestoreOutcome(result with { PreRestoreBackupId = null }, italian));
    }

    [Theory]
    [InlineData(false, "No save files were written", "was empty")]
    [InlineData(true, "Nessun file di salvataggio è stato scritto", "era vuota")]
    public void Restore_zero_write_results_do_not_claim_an_empty_folder(bool italian, string zeroWrites, string unsupportedClaim)
    {
        var noOp = new GameSaveRestoreResultDto("id", true, "Already matched", 0, null);
        string text = GameSaveHookPresenter.RestoreOutcome(noOp, italian);
        Assert.Contains(zeroWrites, text);
        Assert.DoesNotContain(unsupportedClaim, text);
        Assert.Contains(zeroWrites, GameSaveHookPresenter.RestoreOutcome(noOp with { Success = false }, italian));
    }

    [Theory]
    [InlineData(false, "No save files were written", "outcome unconfirmed", "Check the target folder")]
    [InlineData(true, "Nessun file di salvataggio è stato scritto", "non confermato", "Controlla la cartella")]
    public void Missing_restore_receipt_is_unknown_after_a_request_starts(bool italian,
        string zeroWrites, string unknown, string review)
    {
        Assert.Contains(zeroWrites, GameSaveHookPresenter.RestoreUnconfirmedOutcome(false, italian));
        string pending = GameSaveHookPresenter.RestoreUnconfirmedOutcome(true, italian);
        Assert.Contains(unknown, pending);
        Assert.Contains(review, pending);
        Assert.DoesNotContain(zeroWrites, pending);
    }

    [Fact]
    public void Per_game_backups_are_matched_by_label()
    {
        var mine = new GameSaveBackupDto("1", "My Game", 2, 20, DateTime.UtcNow, "x");
        var other = new GameSaveBackupDto("2", "Other", 2, 20, DateTime.UtcNow, "x");

        Assert.True(GameSaveHookPresenter.BelongsToGame(mine, "my game"));
        Assert.False(GameSaveHookPresenter.BelongsToGame(other, "My Game"));
        Assert.Equal("Game", GameSaveHookPresenter.BackupLabel("  \u0001 "));
        Assert.Equal(100, GameSaveHookPresenter.BackupLabel(new string('x', 300)).Length);
    }

    [Fact]
    public void Hook_form_empty_path_means_unset_without_an_error()
    {
        Assert.Equal((null, null), GameSaveHookPresenter.ParseHookForm("  ", "x", "99", false));
    }

    [Theory]
    [InlineData("C:\\tools\\run.bat")]
    [InlineData("C:\\tools\\run.ps1")]
    [InlineData("C:\\tools\\run.lnk")]
    [InlineData("C:\\tools\\run")]
    public void Hook_form_refuses_anything_but_an_exe(string path)
    {
        var (spec, error) = GameSaveHookPresenter.ParseHookForm(path, "", "15", false);
        Assert.Null(spec);
        Assert.Contains(".exe", error);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("61")]
    [InlineData("abc")]
    [InlineData("-5")]
    public void Hook_form_refuses_a_timeout_outside_1_to_60(string timeout)
    {
        var (spec, error) = GameSaveHookPresenter.ParseHookForm("C:\\tools\\run.exe", "", timeout, false);
        Assert.Null(spec);
        Assert.NotNull(error);
    }

    [Fact]
    public void Hook_form_accepts_a_valid_exe_and_trims_quotes()
    {
        var (spec, error) = GameSaveHookPresenter.ParseHookForm("\"C:\\tools\\run.exe\"", "--quiet", "30", false);
        Assert.Null(error);
        Assert.Equal(new GameHookSpec("C:\\tools\\run.exe", "--quiet", 30), spec);
        Assert.Equal(15, GameSaveHookPresenter.ParseHookForm("C:\\tools\\run.exe", "", "", false).Spec!.TimeoutSeconds);
    }

    [Fact]
    public void Hook_form_refuses_control_characters_and_long_arguments()
    {
        Assert.NotNull(GameSaveHookPresenter.ParseHookForm("C:\\a.exe", "a\nb", "5", false).Error);
        Assert.NotNull(GameSaveHookPresenter.ParseHookForm("C:\\a.exe", new string('x', 1025), "5", false).Error);
    }

    [Fact]
    public void Hook_confirmation_names_the_exact_program_and_the_limits()
    {
        var text = GameSaveHookPresenter.HookConfirmationText(
            new GameHooksDto(new GameHookSpec("C:\\t\\pre.exe", "-a", 10), new GameHookSpec("C:\\t\\post.exe", "", 20)), false);

        Assert.Contains("C:\\t\\pre.exe -a (10 s)", text);
        Assert.Contains("C:\\t\\post.exe (20 s)", text);
        Assert.Contains("never as administrator", text);
        Assert.Contains("never starts while Gaming is active", text);
    }
}
