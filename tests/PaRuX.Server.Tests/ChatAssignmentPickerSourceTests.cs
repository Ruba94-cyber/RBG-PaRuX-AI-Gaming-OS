using System;
using System.IO;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Source-only wiring assertions; no WinUI surface or owner endpoint is opened.</summary>
public sealed class ChatAssignmentPickerSourceTests
{
    [Fact]
    public void The_snapshot_picker_does_not_read_core_or_write_on_open_selection_or_dismiss()
    {
        string source = ReadPanelSource();
        string constructor = Between(source, "private RoleProfilePanel(IReadOnlyList<ManagedModelInfo> installedChatModels)",
            "private static bool IsChatPickerModel");
        Assert.Contains("combo.SelectedIndex = -1;", constructor, StringComparison.Ordinal);
        Assert.Contains("combo.SelectionChanged += (_, _) => apply.IsEnabled =", constructor, StringComparison.Ordinal);
        Assert.Contains("Unloaded += (_, _) => Interlocked.Increment(ref _generation);", constructor, StringComparison.Ordinal);
        Assert.DoesNotContain("Loaded +=", constructor, StringComparison.Ordinal);
        Assert.DoesNotContain("RefreshAsync", constructor, StringComparison.Ordinal);
        Assert.DoesNotContain("Client.Current", constructor, StringComparison.Ordinal);
        Assert.DoesNotContain("SetRoleAsync", constructor, StringComparison.Ordinal);
        Assert.DoesNotContain("_applyAll", constructor, StringComparison.Ordinal);
        Assert.DoesNotContain("_advanced", constructor, StringComparison.Ordinal);
        Assert.Contains("if (_chatAssignmentOnly) return;", source, StringComparison.Ordinal);
        Assert.Contains("if (_chatAssignmentOnly || _board == null) return;", source, StringComparison.Ordinal);
        Assert.Contains("if (_chatAssignmentOnly || _busy || operations.Count == 0) return;", source, StringComparison.Ordinal);
        Assert.Contains("public RoleProfilePanel(bool startAdvanced = false)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void First_setup_opens_the_local_picker_only_from_an_explicit_click()
    {
        string source = ReadViewSource("OnboardingView.FirstModel.cs");
        string picker = Between(source, "private async Task ShowLocalChatAssignmentAsync()",
            "private async void FirstModelInstall_Click");
        Assert.Contains("ListManagedModelsAsync(timeout.Token)", picker, StringComparison.Ordinal);
        Assert.Contains("RoleProfilePanel.CreateChatAssignmentPicker(inventory)", picker, StringComparison.Ordinal);
        Assert.Contains("epoch == _firstModelAdviceEpoch", picker, StringComparison.Ordinal);
        Assert.DoesNotContain("SetRoleAsync", picker, StringComparison.Ordinal);
        Assert.DoesNotContain("TryHandoffToModelHub", picker, StringComparison.Ordinal);
        Assert.DoesNotContain("VerifyChatCore", picker, StringComparison.Ordinal);
        string click = source[source.IndexOf("private async void FirstModelInstall_Click", StringComparison.Ordinal)..];
        Assert.Contains("shown.Action == FirstModelRecommendationPresenter.FirstModelHandoff.LocalPicker", click, StringComparison.Ordinal);
        Assert.Contains("await ShowLocalChatAssignmentAsync();", click, StringComparison.Ordinal);

    }

    [Fact]
    public void Offline_setup_opens_only_the_current_local_peer_inventory_without_provider_handoff()
    {
        string source = ReadViewSource("OnboardingView.FirstModel.cs");
        string picker = Between(source, "private async Task ShowLocalChatAssignmentAsync()",
            "private async void FirstModelInstall_Click");
        string offline = Between(picker, "if (offlineBrowse)", "else\n                    inventory");
        Assert.Contains("TryReadReviewedCoreIdentity() is not { } peer", offline);
        Assert.Contains("ReadReviewedManagedModelsAsync(peer, timeout.Token)", offline);
        Assert.Contains("TryReadReviewedCoreIdentity() != peer", offline);
        Assert.DoesNotContain("ListManagedModelsAsync", offline);
        Assert.DoesNotContain("FindModelRequested", offline);
        Assert.Contains("ReferenceEquals(_modelAdvice, advice)", picker);
        string click = Between(source, "private async void FirstModelInstall_Click", "private async void FirstModelOther_Click");
        string localAction = Between(click, "shown.Action == FirstModelRecommendationPresenter.FirstModelHandoff.LocalPicker",
            "shown.Action != FirstModelRecommendationPresenter.FirstModelHandoff.ReviewedCatalogueFile");
        Assert.Contains("await ShowLocalChatAssignmentAsync();", localAction);
        Assert.DoesNotContain("FindModelRequested", localAction);
        Assert.Contains("Saved catalogue option (not installed): ", source);
    }

    [Fact]
    public void Only_the_apply_button_can_submit_one_checked_local_chat_choice()
    {
        string source = ReadPanelSource();
        Assert.Contains("apply.Click += async (_, _) => await ApplyChatPickerSelectionAsync(combo, apply, choices);",
            source, StringComparison.Ordinal);
        Assert.Contains("new OnboardingChatAssignmentFile(m.FilePath, m.SizeBytes, m.LastWriteTimeUtc", source, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(choice, selection)", source, StringComparison.Ordinal);
        Assert.Contains("CorporateModelImportPolicy.IsAcceptableModel(model.FileName, model.SizeBytes)", source, StringComparison.Ordinal);
        Assert.Contains("OnboardingChatAssignmentFile.IsUnreviewableSplit(model.FileName, model.SplitSet is not null)",
            source, StringComparison.Ordinal);
        Assert.Contains("Split models require whole-set review in Model Hub", source, StringComparison.Ordinal);
        Assert.Contains("FileAttributes.ReparsePoint", source, StringComparison.Ordinal);
        Assert.Contains("FileAttributes.Offline", source, StringComparison.Ordinal);

        string apply = Between(source, "private async Task ApplyChatPickerSelectionAsync", "public RoleProfilePanel(bool startAdvanced");
        Assert.Contains("!_chatAssignmentOnly || !IsLoaded || _busy || SelectedChatChoice(combo, choices)", apply, StringComparison.Ordinal);
        Assert.Contains("!IsLocalChatAssignmentPath(path)", apply, StringComparison.Ordinal);
        Assert.Contains("!CorporateMode.IsActive && CorporateModelImportPolicy.IsFallbackOnlyModelPath(path)", apply, StringComparison.Ordinal);
        Assert.Contains("await ModelRolesClient.Current.SetRoleAsync(\"standard\", path, timeout.Token);",
            apply, StringComparison.Ordinal);
        Assert.Contains("using FileStream? lease = choice.File.TryOpen();", apply, StringComparison.Ordinal);
        Assert.True(apply.IndexOf("if (lease is null)", StringComparison.Ordinal) <
            apply.IndexOf("SetRoleAsync(", StringComparison.Ordinal));
        Assert.Contains("CancellationTokenSource(TimeSpan.FromSeconds(15))", apply, StringComparison.Ordinal);
        Assert.Equal(1, apply.Split("SetRoleAsync(", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("VerifyLocalChat", apply, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadClient", apply, StringComparison.Ordinal);
        Assert.DoesNotContain("LoadManagedModel", apply, StringComparison.Ordinal);
        Assert.DoesNotContain("RefreshAsync", apply, StringComparison.Ordinal);
        Assert.Contains("if (!IsLoaded || generation != _generation) return;", apply, StringComparison.Ordinal);
    }

    [Fact]
    public void IsFallbackOnlyModelPath_matches_bundled_fallback_filenames_only()
    {
        Assert.True(PaRuX.Contracts.CorporateModelImportPolicy.IsFallbackOnlyModelPath(@"C:\Models\Qwen3.5-4B-Q4_K_M.gguf"));
        Assert.True(PaRuX.Contracts.CorporateModelImportPolicy.IsFallbackOnlyModelPath(@"D:\models\qwen3.5-4b-uncensored-q4_k_m.gguf"));
        Assert.False(PaRuX.Contracts.CorporateModelImportPolicy.IsFallbackOnlyModelPath(@"C:\Models\Qwen3-4B-Q4_K_M.gguf"));
        Assert.False(PaRuX.Contracts.CorporateModelImportPolicy.IsFallbackOnlyModelPath(null));
        Assert.False(PaRuX.Contracts.CorporateModelImportPolicy.IsFallbackOnlyModelPath("   "));
    }

    private static string Between(string text, string start, string end)
    {
        int begin = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int finish = text.IndexOf(end, begin + start.Length, StringComparison.Ordinal);
        Assert.True(finish > begin);
        return text[begin..finish];
    }

    private static string ReadPanelSource() => ReadViewSource("RoleProfilePanel.cs");

    private static string ReadViewSource(string file)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root!.FullName, "src", "PaRuX.App", "Views", file));
    }
}
