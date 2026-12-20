using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ReviewedChatSelectionIntentTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-intent-").FullName;
    private readonly string _models;
    private string Sidecar => Path.Combine(_root, "chat-model-routing.json");
    private string Mirror => Path.Combine(_root, "settings.json");

    public ReviewedChatSelectionIntentTests()
    {
        _models = Directory.CreateDirectory(Path.Combine(_root, "models")).FullName;
        File.WriteAllText(Path.Combine(_models, "first.gguf"), "first");
        File.WriteAllText(Path.Combine(_models, "second.gguf"), "second");
    }

    private string Intent() => ChatRoutingPreferenceStore.ReadReviewedSelectionIntent(_root);

    private ReviewedChatSelectionRequest Request(string intent, string file = "second.gguf")
    {
        var info = new FileInfo(Path.Combine(_models, file));
        return new(file, info.Length, info.LastWriteTimeUtc, intent);
    }

    private void Select(string? model = null) =>
        ChatRoutingPreferenceStore.Set(new SetChatRoutingPreferenceRequest
        {
            Mode = model is null ? RouteMode.Auto : RouteMode.Manual,
            ManualModelFileName = model
        }, _root, _models);

    [Theory]
    [InlineData("repeat-auto")]
    [InlineData("repeat-manual")]
    [InlineData("a-b-a")]
    [InlineData("same-reviewed-apply")]
    [InlineData("external-generation")]
    public void Previously_pending_confirmation_cannot_supersede_a_new_owner_action(string scenario)
    {
        string? initial = scenario == "repeat-auto" ? null : "first.gguf";
        Select(initial);
        var pending = Request(Intent());
        switch (scenario)
        {
            case "a-b-a":
                Select("second.gguf");
                Select(initial);
                break;
            case "same-reviewed-apply":
                ChatRoutingPreferenceStore.ApplyReviewedSelectionIntent(Request(pending.Intent, initial!), _root, _models);
                break;
            case "external-generation":
                // Simulate reopening the current-format store under another cooperating
                // process: both durable records have a new generation, but the selector is unchanged.
                Guid generation = Guid.NewGuid();
                Update(Sidecar, "IntentGeneration", generation.ToString("D"));
                Update(Mirror, "ChatRoutingIntentGeneration", generation.ToString("N"));
                break;
            default:
                Select(initial);
                break;
        }
        Assert.NotEqual(pending.Intent, Intent());
        var before = (File.ReadAllText(Sidecar), File.ReadAllText(Mirror));
        Assert.Throws<ReviewedLocalChatModelChangedException>(() =>
            ChatRoutingPreferenceStore.ApplyReviewedSelectionIntent(pending, _root, _models));
        Assert.Equal(before, (File.ReadAllText(Sidecar), File.ReadAllText(Mirror)));
        Assert.Equal(initial, ChatRoutingPreferenceStore.GetDto(_root).ManualModelFileName);
    }

    [Theory]
    [InlineData("sidecar-only-advanced")]
    [InlineData("mirror-only-advanced")]
    [InlineData("lost-generation")]
    [InlineData("deleted-sidecar")]
    public void Half_written_legacy_or_restored_state_is_not_a_new_authorization(string state)
    {
        Select("first.gguf");
        var pending = Request(Intent());
        Guid generation = Guid.NewGuid();
        switch (state)
        {
            case "sidecar-only-advanced": Update(Sidecar, "IntentGeneration", generation.ToString("D")); break;
            case "mirror-only-advanced": Update(Mirror, "ChatRoutingIntentGeneration", generation.ToString("N")); break;
            case "lost-generation": Update(Mirror, "ChatRoutingIntentGeneration", null); break;
            case "deleted-sidecar": File.Delete(Sidecar); break;
        }
        Assert.Throws<ReviewedLocalChatModelChangedException>(() => Intent());
        Assert.Throws<ReviewedLocalChatModelChangedException>(() =>
            ChatRoutingPreferenceStore.ApplyReviewedSelectionIntent(pending, _root, _models));
        // A fresh explicit write repairs coherence, but cannot restore the pending dialog's token.
        Select("first.gguf");
        Assert.NotEqual(pending.Intent, Intent());
    }

    [Fact]
    public void Successful_review_rotates_persisted_generation_and_ordinary_reads_leave_it_alone()
    {
        string initial = Intent();
        var pending = Request(initial);
        string sidecar = File.Exists(Sidecar) ? File.ReadAllText(Sidecar) : "";
        Assert.Throws<OperationCanceledException>(() =>
            ChatRoutingPreferenceStore.ApplyReviewedSelectionIntent(pending, _root, _models, new CancellationToken(true)));
        Assert.Equal(sidecar, File.Exists(Sidecar) ? File.ReadAllText(Sidecar) : "");
        var committed = ChatRoutingPreferenceStore.ApplyReviewedSelectionIntent(pending, _root, _models);
        Assert.NotEqual(initial, committed.Intent);
        Assert.Equal("parux-manual:second.gguf", committed.Preference.Selector);
        Assert.Equal(committed.Preference.Selector, ChatRoutingPreferenceStore.GetDto(_root).Selector);
        Assert.Equal("second.gguf", ChatRoutingPreferenceStore.ResolveAndPersist("parux-manual:second.gguf", _root, _models)
            .ManualModelFileName);
        Assert.Equal(committed.Intent, Intent());
        Guid generation = JsonNode.Parse(File.ReadAllText(Sidecar))!["IntentGeneration"]!.GetValue<Guid>();
        Assert.Equal(committed.Intent[32..], generation.ToString("N"));
        Assert.Equal(committed.Intent[32..], JsonNode.Parse(File.ReadAllText(Mirror))!["ChatRoutingIntentGeneration"]!.GetValue<string>());
    }

    [Fact]
    public void Restoring_the_exact_original_archive_and_following_with_rollback_does_not_resurrect_a_review()
    {
        Select("first.gguf");
        var pending = Request(Intent());
        string saved = File.ReadAllText(Mirror);
        ChatRoutingPreferenceStore.RestoreSettingsAndRetireReviewedIntent(saved, _root);
        Assert.NotEqual(saved, File.ReadAllText(Mirror));
        Assert.Throws<ReviewedLocalChatModelChangedException>(() =>
            ChatRoutingPreferenceStore.ApplyReviewedSelectionIntent(pending, _root, _models));
        Assert.Equal("first.gguf", ChatRoutingPreferenceStore.GetDto(_root).ManualModelFileName);
        // Rollback invokes the same commit method. A later explicit save may
        // make the same selector usable again, but not the original pending review.
        ChatRoutingPreferenceStore.RestoreSettingsAndRetireReviewedIntent(saved, _root);
        Select("first.gguf");
        Assert.NotEqual(pending.Intent, Intent());
        Assert.Throws<ReviewedLocalChatModelChangedException>(() =>
            ChatRoutingPreferenceStore.ApplyReviewedSelectionIntent(pending, _root, _models));
    }

    [Fact]
    public void Rollback_removal_without_a_previous_settings_file_retires_an_empty_preference_checkpoint()
    {
        var pending = Request(Intent());
        ChatRoutingPreferenceStore.RestoreSettingsAndRetireReviewedIntent("{}", _root);
        ChatRoutingPreferenceStore.RemoveSettingsAndRetireReviewedIntent(_root);
        Assert.False(File.Exists(Mirror));
        Assert.False(File.Exists(Sidecar));
        Assert.NotEqual(pending.Intent, Intent());
        Assert.Throws<ReviewedLocalChatModelChangedException>(() =>
            ChatRoutingPreferenceStore.ApplyReviewedSelectionIntent(pending, _root, _models));
    }

    [Fact]
    public void Pre_generation_selection_requires_one_explicit_save_before_a_guarded_review()
    {
        Select("first.gguf");
        Update(Sidecar, "IntentGeneration", null);
        Update(Mirror, "ChatRoutingIntentGeneration", null);
        Assert.Equal("first.gguf", ChatRoutingPreferenceStore.GetDto(_root).ManualModelFileName);
        Assert.Throws<ReviewedLocalChatModelChangedException>(() => Intent());
        Select("first.gguf");
        Assert.Equal(64, Intent().Length);
    }

    private static void Update(string file, string field, string? value)
    {
        var root = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        if (value is null) root.Remove(field);
        else root[field] = value;
        File.WriteAllText(file, root.ToJsonString());
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
