using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalDraftRevisionConsentTests
{
    private const string Social = ApproveGoalResearchDraftRequest.SocialPostFormat;

    private static GoalDraftRevisionConsent Consent() => new(new("Original draft", 2, null));

    [Fact]
    public void RequiresAffirmativeApprovalAndReturnsTheLiteralApprovedRecipe()
    {
        var consent = Consent();
        Assert.Null(consent.GetExactApproval(" Revised draft ", 3, Social));
        Assert.True(consent.Approve(" Revised draft ", 3, Social));
        Assert.Equal(new GoalDraftRevisionConsent.Recipe(" Revised draft ", 3, Social),
            consent.GetExactApproval(" Revised draft ", 3, Social));
    }

    [Fact]
    public void AnUnobservedControlChangeCannotSubstituteAnyApprovedField()
    {
        var consent = Consent();
        Assert.True(consent.Approve("Revised", 3, Social));
        Assert.Null(consent.GetExactApproval("Revised ", 3, Social));
        Assert.Null(consent.GetExactApproval("Revised", 4, Social));
        Assert.Null(consent.GetExactApproval("Revised", null, Social));
        Assert.Null(consent.GetExactApproval("Revised", 3, null));
    }

    [Fact]
    public void EditingBackOrReplacingTheReviewDoesNotRestoreConsent()
    {
        var consent = Consent();
        Assert.True(consent.Approve("Revised", 3, Social));
        consent.Retire();
        Assert.Null(consent.GetExactApproval("Revised", 3, Social));
        Assert.Null(Consent().GetExactApproval("Revised", 3, Social));
        Assert.True(consent.Approve("Revised", 3, Social));
        Assert.NotNull(consent.GetExactApproval("Revised", 3, Social));
    }

    [Fact]
    public void UnchangedOrInvalidInputsCannotBeApprovedAndRetireAnOldApproval()
    {
        var consent = Consent();
        Assert.True(consent.Approve("Revised", 3, Social));
        Assert.False(consent.Approve("Original draft", 2, null));
        Assert.Null(consent.GetExactApproval("Revised", 3, Social));
        Assert.False(consent.Approve(" ", 3, null));
        Assert.False(consent.Approve("Revised", null, null));
        Assert.False(consent.Approve("Revised", 0, null));
        Assert.False(consent.Approve("Revised", 11, null));
        Assert.False(consent.Approve("Revised", 3, "other"));
    }
}
