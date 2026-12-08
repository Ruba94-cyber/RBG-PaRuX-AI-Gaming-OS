using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchApprovalStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-goal-approval-").FullName;

    [Fact]
    public void One_approval_survives_restart_and_a_scope_change_gets_a_different_revision()
    {
        GoalResearchApprovalStore store = new(_root);
        var hosts = new List<string> { "One.example.com", "two.example.com" };
        var original = new GoalResearchScope("report design trends", hosts, 4);
        var first = store.Approve(new(original, 60, true));
        hosts.Add("three.example.com");

        GoalResearchApprovalStore restarted = new(_root);
        var read = restarted.Read(first.Revision);
        Assert.NotNull(read);
        Assert.Equal("report design trends", read!.Scope.SearchPhrase);
        Assert.Equal(new[] { "one.example.com", "two.example.com" }.AsEnumerable(), read.Scope.ApprovedHosts);
        Assert.Equal(60, read.IntervalMinutes);

        var second = restarted.Approve(new(original, 60, true));
        var cadenceChanged = restarted.Approve(new(first.Scope, 120, true));
        Assert.NotEqual(first.Revision, second.Revision);
        Assert.NotEqual(first.Revision, cadenceChanged.Revision);
        Assert.Equal(first.ApprovedUtc, restarted.Approve(new(first.Scope, 60, true)).ApprovedUtc);
        Assert.Equal(3, Directory.GetFiles(_root, "*.json").Length);
    }

    [Fact]
    public void Changed_or_unreadable_approval_cannot_be_used_or_silently_overwritten()
    {
        GoalResearchApprovalStore store = new(_root);
        var request = new ApproveGoalResearchScopeRequest(new("report design trends", ["one.example.com"], 4), 60, true);
        var receipt = store.Approve(request);
        string path = Path.Combine(_root, receipt.Revision + ".json");
        string changed = File.ReadAllText(path).Replace("report design trends", "other public data", StringComparison.Ordinal);
        File.WriteAllText(path, changed);

        Assert.Throws<InvalidOperationException>(() => store.Read(receipt.Revision));
        Assert.Throws<InvalidOperationException>(() => store.Approve(request));
        Assert.Equal(changed, File.ReadAllText(path));
    }

    [Theory]
    [InlineData(false, 60)]
    [InlineData(true, 59)]
    [InlineData(true, 43201)]
    public void Missing_approval_or_out_of_range_interval_writes_nothing(bool confirmed, int minutes)
    {
        GoalResearchApprovalStore store = new(_root);
        Assert.Throws<InvalidGoalResearchRequestException>(() =>
            store.Approve(new(new("report design trends", ["one.example.com"], 4), minutes, confirmed)));
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public void Private_draft_is_versioned_separately_and_never_appears_in_collection_projection()
    {
        GoalResearchApprovalStore store = new(_root);
        var scope = new GoalResearchScope("public design trends", ["one.example.com"], 4);
        var request = new ApproveGoalResearchScopeRequest(scope, 60, true);
        var recipe = new GoalResearchDraftRecipe(1, "Private product idea: collect ten candidate outlines.", 10);
        var collection = store.Approve(request);
        var draft = store.ApproveDraft(request, recipe, true);
        var otherGoal = store.ApproveDraft(request, recipe with { PrivateGoal = recipe.PrivateGoal + " " }, true);
        var otherLimit = store.ApproveDraft(request, recipe with { MaximumIdeas = 3 }, true);
        var restarted = new GoalResearchApprovalStore(_root);

        Assert.NotEqual(collection.Revision, draft.Revision);
        Assert.NotEqual(draft.Revision, otherGoal.Revision);
        Assert.NotEqual(draft.Revision, otherLimit.Revision);
        Assert.Equal(recipe, restarted.ReadDraftRecipe(draft.Revision));
        Assert.Null(restarted.ReadDraftRecipe(collection.Revision));
        Assert.Equal(draft.ApprovedUtc, restarted.ApproveDraft(request, recipe, true).ApprovedUtc);
        Assert.Equal(scope.SearchPhrase, restarted.Read(draft.Revision)!.Scope.SearchPhrase);
        Assert.False(System.Text.Json.JsonSerializer.Serialize(restarted.Read(draft.Revision)).Contains(recipe.PrivateGoal));
        Assert.Equal(4, Directory.GetFiles(_root, "*.json").Length);
    }

    [Fact]
    public void Social_format_is_private_explicit_and_versioned_without_changing_legacy_digest()
    {
        GoalResearchApprovalStore store = new(_root);
        var request = new ApproveGoalResearchScopeRequest(new("public trends", ["one.example.com"], 2), 60, true);
        var legacy = new GoalResearchDraftRecipe(1, "Private goal", 3);
        var previous = store.ApproveDraft(request, legacy, true);
        var legacyBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 2,
            Scope = request.Scope,
            IntervalMinutes = request.IntervalMinutes,
            Recipe = new { legacy.Version, legacy.PrivateGoal, legacy.MaximumIdeas }
        });
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(legacyBytes)).ToLowerInvariant(),
            previous.Revision);
        var social = legacy with { OutputFormat = ApproveGoalResearchDraftRequest.SocialPostFormat };
        var saved = store.ApproveDraft(request, social, true);
        Assert.NotEqual(previous.Revision, saved.Revision);
        GoalResearchApprovalStore restarted = new(_root);
        Assert.Equal(legacy, restarted.ReadDraftRecipe(previous.Revision));
        Assert.Equal(social, restarted.ReadDraftRecipe(saved.Revision));
        Assert.DoesNotContain("social-post", System.Text.Json.JsonSerializer.Serialize(restarted.Read(saved.Revision)));
        Assert.Throws<InvalidGoalResearchRequestException>(() =>
            store.ApproveDraft(request, legacy with { OutputFormat = "publish" }, true));
    }

    [Theory]
    [InlineData(true, false, 1, 10)]
    [InlineData(false, true, 1, 10)]
    [InlineData(true, true, 2, 10)]
    [InlineData(true, true, 1, 11)]
    [InlineData(true, true, 1, 0)]
    public void Unapproved_or_invalid_draft_is_not_persisted(bool scopeApproved, bool recipeApproved, int version, int count)
    {
        GoalResearchApprovalStore store = new(_root);
        var request = new ApproveGoalResearchScopeRequest(new("public trends", ["one.example.com"], 2), 60, scopeApproved);
        Assert.Throws<InvalidGoalResearchRequestException>(() =>
            store.ApproveDraft(request, new(version, "Private goal", count), recipeApproved));
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public void Omitted_or_edited_private_goal_never_downgrades_to_collection_approval()
    {
        GoalResearchApprovalStore store = new(_root);
        var request = new ApproveGoalResearchScopeRequest(new("public trends", ["one.example.com"], 2), 60, true);
        var receipt = store.ApproveDraft(request, new(1, "Private goal", 3), true);
        string file = Path.Combine(_root, receipt.Revision + ".json");
        var document = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        document["Recipe"]!["PrivateGoal"] = "Changed goal";
        File.WriteAllText(file, document.ToJsonString());
        Assert.Throws<InvalidOperationException>(() => store.ReadDraftRecipe(receipt.Revision));
        document.Remove("Recipe");
        File.WriteAllText(file, document.ToJsonString());
        Assert.Throws<InvalidOperationException>(() => store.Read(receipt.Revision));
    }

    [Fact]
    public void Legacy_receipt_without_recipe_is_still_valid_and_does_not_opt_in()
    {
        GoalResearchApprovalStore store = new(_root);
        var request = new ApproveGoalResearchScopeRequest(new("public trends", ["one.example.com"], 2), 60, true);
        var receipt = store.Approve(request);
        string file = Path.Combine(_root, receipt.Revision + ".json");
        // The pre-recipe format serialized exactly the projected receipt.
        File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(receipt));
        Assert.Equal(receipt.Revision, store.Read(receipt.Revision)!.Revision);
        Assert.Null(store.ReadDraftRecipe(receipt.Revision));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
