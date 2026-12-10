using System;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal sealed class GoalDraftRevisionConsent
{
    internal sealed record Recipe(string PrivateGoal, int MaximumIdeas, string? OutputFormat);

    private readonly Recipe _original;
    private Recipe? _approved;

    public GoalDraftRevisionConsent(Recipe original) => _original = original;

    public void Retire() => _approved = null;

    public bool Approve(string goal, int? maximumIdeas, string? format)
    {
        Retire();
        var recipe = Candidate(goal, maximumIdeas, format);
        if (recipe is null || recipe == _original) return false;
        _approved = recipe;
        return true;
    }

    public Recipe? GetExactApproval(string goal, int? maximumIdeas, string? format)
    {
        return _approved is { } approved && approved == Candidate(goal, maximumIdeas, format) ? approved : null;
    }

    private static Recipe? Candidate(string goal, int? count, string? format) =>
        !string.IsNullOrWhiteSpace(goal) && goal.Length <= ApproveGoalResearchDraftRequest.MaximumPrivateGoalCharacters
        && count is >= 1 and <= 10
        && (format is null || format == ApproveGoalResearchDraftRequest.SocialPostFormat)
            ? new Recipe(goal, count.Value, format)
            : null;
}
