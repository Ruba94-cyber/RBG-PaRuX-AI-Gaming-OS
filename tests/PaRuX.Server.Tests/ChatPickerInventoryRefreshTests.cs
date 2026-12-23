using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatPickerInventoryRefreshTests
{
    private static ManagedModelInfo File(string name, string? alias = null) => new() { FileName = name, Alias = alias };

    [Fact]
    public void A_restored_exact_pin_becomes_present_without_substituting_alias_or_sibling()
    {
        ManagedModelInfo[] prior = [File("older-Q8.gguf", "exact-Q4.gguf")];
        ManagedModelInfo[] restored = [.. prior, File("exact-Q4.gguf")];
        Assert.True(ChatPickerInventoryRefresh.IsUsable(prior));
        Assert.True(ChatPickerInventoryRefresh.IsUsable(restored));
        Assert.False(ChatPickerInventoryRefresh.HasExactPin(prior, "exact-Q4.gguf"));
        Assert.True(ChatPickerInventoryRefresh.HasExactPin(restored, "EXACT-Q4.GGUF"));
        Assert.False(ChatPickerInventoryRefresh.HasExactPin(restored, "exact-Q6.gguf"));
    }

    [Fact]
    public void A_confirmed_empty_list_is_distinct_from_no_receipt()
    {
        Assert.True(ChatPickerInventoryRefresh.IsUsable([]));
        Assert.False(ChatPickerInventoryRefresh.IsUsable(null));
        Assert.False(ChatPickerInventoryRefresh.HasExactPin([], "model.gguf"));
    }

    [Theory]
    [InlineData("folder/model.gguf")]
    [InlineData("folder\\model.gguf")]
    [InlineData("drive:model.gguf")]
    [InlineData("model.gguf ")]
    [InlineData("model.safetensors")]
    [InlineData("")]
    public void Invalid_inventory_does_not_replace_the_previous_projection(string name) =>
        Assert.False(ChatPickerInventoryRefresh.IsUsable([File("valid.gguf"), File(name)]));

    [Fact]
    public void Case_aliased_inventory_cannot_confirm_one_windows_model()
    {
        ManagedModelInfo[] aliases = [File("same.gguf"), File("SAME.GGUF")];
        Assert.False(ChatPickerInventoryRefresh.IsUsable(aliases));
        Assert.False(ChatPickerInventoryRefresh.HasExactPin(aliases, "Same.gguf"));
        Assert.True(ChatPickerInventoryRefresh.IsUsable([File("ordinary.GGUF")]));
    }

    [Fact]
    public void Refresh_rebuilds_choices_only_after_verified_inventory_and_never_persists_them()
    {
        string simple = Read("Views", "ChatView.SimpleMode.cs");
        Assert.Contains("await RefreshPickerInventoryAsync()", simple);
        Assert.Contains("target is null || !target.IsEnabled", simple);
        string action = Between(simple, "private async Task RefreshPickerInventoryAsync(", "private async Task RefreshPickerContextAsync(");
        Ordered(action, "TryReadReviewedCoreIdentity() is not { } peer",
            "ReadReviewedManagedModelsAsync(peer, timeout.Token)", "if (!OwnsPicker()) return;",
            "!ChatPickerInventoryRefresh.IsUsable(models)", "_suppressModelSelectorEvents = true;",
            "ProjectChatModelChoices(selected, models)", "AddUnreadableModelPreferenceNotice();",
            "_suppressModelSelectorEvents = false;");
        Assert.Contains("ReferenceEquals(ModelSelector.SelectedItem, priorItem)", action);
        Assert.DoesNotContain("SetChatPreferenceAsync", action);
        Assert.DoesNotContain("SettingsStore.Current.Save()", action);
        Assert.DoesNotContain("ApplyChatModelChoiceAsync", action);
        string project = Between(Read("Views", "ChatView.ModelRouting.cs"), "private bool ProjectChatModelChoices(", "private void AddUnreadableModelPreferenceNotice(");
        Assert.Contains("Tag = selectedSelector, IsEnabled = false", project);
        Assert.DoesNotContain("SettingsStore.Current", project);

        string transport = Between(Read("Services", "ModelDownloadClient.cs"), "ReadReviewedManagedModelsAsync(", "ListExternalModelsAsync(");
        Ordered(transport, "TryReadReviewedCoreIdentity() != peer", "\"/api/v1/models/library\",", "null, ct, method: HttpMethod.Get",
            "TryReadReviewedCoreIdentity() != peer");
        // The picker takes the default, so it never asks for split-set update review.
        Assert.Contains("bool includeSplitUpdateReview = false", transport);
        Assert.DoesNotContain("EnsureRunningAsync", transport);
    }

    private static string Read(string area, string file)
    {
        string relative = Path.Combine("src", "PaRuX.App", area, file);
        for (DirectoryInfo? root = new(AppContext.BaseDirectory); root is not null; root = root.Parent)
        {
            string path = Path.Combine(root.FullName, relative);
            if (System.IO.File.Exists(path)) return System.IO.File.ReadAllText(path).ReplaceLineEndings("\n");
        }
        throw new FileNotFoundException(relative);
    }

    private static string Between(string text, string start, string end)
    {
        int first = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(first >= 0, start);
        int last = text.IndexOf(end, first + start.Length, StringComparison.Ordinal);
        Assert.True(last > first, end);
        return text[first..last];
    }

    private static void Ordered(string text, params string[] parts)
    {
        int offset = 0;
        foreach (string part in parts)
        {
            int index = text.IndexOf(part, offset, StringComparison.Ordinal);
            Assert.True(index >= 0, part);
            offset = index + part.Length;
        }
    }
}
