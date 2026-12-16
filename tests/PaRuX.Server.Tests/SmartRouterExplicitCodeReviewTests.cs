using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SmartRouterExplicitCodeReviewTests
{
    [Theory]
    [InlineData("Review this code for regressions.", "reviewer")]
    [InlineData("Please, review my codebase.", "reviewer")]
    [InlineData("Could you review this code?", "reviewer")]
    [InlineData("Revisiona questo codice.", "reviewer")]
    [InlineData("Per favore, rivedi questo codice.", "reviewer")]
    [InlineData("Puoi rivedere il codice?", "reviewer")]
    [InlineData("Implement a code review feature.", "coding")]
    [InlineData("Implementa un programma per la revisione del codice.", "coding")]
    [InlineData("Explain the phrase \"review this code\".", "coding")]
    [InlineData("\"Review this code\" is a sample prompt.", "coding")]
    [InlineData("Do not review this code; implement the feature instead.", "coding")]
    [InlineData("Non revisionare questo codice; implementa la funzione.", "coding")]
    [InlineData("Review this code_review function.", "coding")]
    [InlineData("Review this code.review function.", "coding")]
    [InlineData("Edit this photo to show \"review this code\".", "image_edit")]
    [InlineData("Create a video about how to review this code.", "video")]
    [InlineData("Create an image of a code review tool.", "image")]
    public void AutomaticLocalChatUsesTheTaskRoleWithoutStartingAModel(string prompt, string expectedRole) =>
        Assert.Equal(expectedRole, SmartRouterService.ResolveRequestedRole(new RouteRequest { PromptText = prompt }));

    [Theory]
    [InlineData(" coding ", null, "coding")]
    [InlineData("standard", "reviewer", "standard")]
    [InlineData("uncensored", null, "uncensored")]
    [InlineData(null, "fast", "fast")]
    [InlineData(null, "uncensored", "standard")]
    public void ExplicitRoleAndAdmittedWorkerTaskKeepTheirExistingPrecedence(string? role, string? task, string expected) =>
        Assert.Equal(expected, SmartRouterService.ResolveRequestedRole(new RouteRequest
        {
            Role = role,
            TaskType = task,
            PromptText = "Review this code for regressions."
        }));
}
