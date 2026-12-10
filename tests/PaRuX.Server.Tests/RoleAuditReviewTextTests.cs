using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RoleAuditReviewTextTests
{
    private const string Digest = "abcdef012345abcdef012345";

    [Theory]
    [InlineData("device", false, "Paired device: Operator → Viewer")]
    [InlineData("device", true, "Dispositivo abbinato: Operatore → Sola lettura")]
    [InlineData("web", false, "Browser session: Operator → Viewer")]
    [InlineData("web", true, "Sessione browser: Operatore → Sola lettura")]
    public void Reviewed_transition_explains_the_exact_change_without_identifiers(string kind, bool italian, string expected)
    {
        var row = Row($"target={kind}:{Digest} from=operator to=viewer");
        Assert.Equal(expected, RoleAuditReviewText.Format(row, checkpointMatched: true, italian));
        Assert.Null(RoleAuditReviewText.Format(row, checkpointMatched: false, italian));
    }

    [Theory]
    [InlineData("target=device:private-identifier from=operator to=viewer")]
    [InlineData("target=web:" + Digest + " from=operator to=viewer extra=private")]
    [InlineData("target=device:" + Digest + " from=admin to=viewer")]
    [InlineData("target=web:" + Digest + " from=operator to=operator")]
    [InlineData("target=web:" + Digest + " from=operator  to=viewer")]
    public void Unrecognized_details_are_not_rendered(string detail) =>
        Assert.Null(RoleAuditReviewText.Format(Row(detail), checkpointMatched: true, italian: false));

    [Theory]
    [InlineData("http.role.request", "desktop")]
    [InlineData("role.set", "device")]
    public void Other_actions_or_subjects_do_not_get_transition_labels(string action, string subject)
    {
        AuditEntry row = Row($"target=device:{Digest} from=blocked to=viewer");
        row.Action = action;
        row.Subject = subject;
        Assert.Null(RoleAuditReviewText.Format(row, checkpointMatched: true, italian: false));
    }

    [Theory]
    [InlineData(true, 101, 100, false, "Only the most recent entries are shown.")]
    [InlineData(true, 101, 100, true, "Sono mostrate solo le voci più recenti.")]
    [InlineData(true, 100, 100, false, null)]
    [InlineData(false, 101, 100, false, null)]
    [InlineData(true, 0, 0, false, null)]
    public void Expanded_review_labels_only_successful_truncated_windows(
        bool intact, int total, int shown, bool italian, string? expected)
    {
        Assert.InRange(ActivityLogReviewWindow.Limit, 16, 500);
        Assert.Equal(expected, ActivityLogReviewWindow.OmittedEntriesNotice(
            new AuditVerification { Intact = intact, Entries = total }, shown, italian));
    }

    [Theory]
    [InlineData(false, 20, 7L, false, "First mismatch at entry 7.")]
    [InlineData(false, 20, 21L, true, "Prima discrepanza alla voce 21.")]
    [InlineData(false, 0, 1L, false, "First mismatch at entry 1.")]
    [InlineData(false, 20, 22L, false, null)]
    [InlineData(false, 20, 0L, false, null)]
    [InlineData(false, 0, null, false, null)]
    [InlineData(true, 20, 7L, false, null)]
    public void Audit_failure_position_requires_a_bounded_mismatch_from_the_failed_snapshot(
        bool intact, int total, long? position, bool italian, string? expected)
    {
        var result = new AuditVerification
        {
            Intact = intact, Entries = total, FirstBrokenSequence = position, Message = "synthetic private detail"
        };
        Assert.Equal(expected, ActivityLogReviewWindow.FailurePositionNotice(result, italian));
    }

    private static AuditEntry Row(string detail) => new() { Action = "role.set", Subject = "desktop", Detail = detail };
}
