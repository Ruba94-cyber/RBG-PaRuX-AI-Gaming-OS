using System;
using System.IO;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Source-level contracts for the profile-aware shell. Visual behavior and
/// focus order still require real WinUI/FlaUI checks on the Windows developer PC.</summary>
public sealed class ProfileSurfaceUiContractTests
{
    [Fact]
    public void Shell_and_deep_links_share_the_same_profile_filter()
    {
        string mode = Read("src", "PaRuX.App", "MainWindow.ModeTabs.cs");
        string workspaces = Read("src", "PaRuX.App", "MainWindow.Workspaces.cs");
        Assert.Contains("GetOrderedAutomationIds(studio, gaming, selected, corporate)", mode, StringComparison.Ordinal);
        Assert.Contains("EnsureWorkspaceFitsSetupProfile()", mode, StringComparison.Ordinal);
        Assert.Contains("IsWorkspaceAllowedForSetup(tag)", workspaces, StringComparison.Ordinal);
        Assert.Contains("if (!IsWorkspaceAllowedForSetup(NavigationItemFor(workspace).Tag as string))", workspaces, StringComparison.Ordinal);
        Assert.Contains("selected.Visibility != Visibility.Visible", workspaces, StringComparison.Ordinal);
        Assert.Contains("WorkspaceSectionHeader.Content = corporate", mode, StringComparison.Ordinal);
    }

    [Fact]
    public void Keyboard_shortcuts_and_the_compact_advanced_control_obey_profile()
    {
        string accessibility = Read("src", "PaRuX.App", "MainWindow.Accessibility.cs");
        string responsive = Read("src", "PaRuX.App", "MainWindow.Responsive.cs");
        string bubble = Read("src", "PaRuX.App", "Windows", "BubbleWindow.xaml.cs");
        Assert.Contains("!PaRuX.Contracts.CorporateMode.IsActive", accessibility, StringComparison.Ordinal);
        Assert.Contains("CurrentSetupPlan.ShowAiWorkspaces", accessibility, StringComparison.Ordinal);
        Assert.Contains("activeProfile, corporate", accessibility, StringComparison.Ordinal);
        Assert.Contains("SetupProfile.GamingOnly", responsive, StringComparison.Ordinal);
        Assert.Contains("AiBubbleAllowedForSetup", bubble, StringComparison.Ordinal);
    }

    [Fact]
    public void Corporate_hides_inapplicable_chat_controls_but_keeps_documents()
    {
        string chat = Read("src", "PaRuX.App", "Views", "ChatView.SimpleMode.cs");
        string xaml = Read("src", "PaRuX.App", "Views", "ChatView.xaml");
        Assert.Contains("HomeImageSuggestion.Visibility = Visibility.Collapsed", chat, StringComparison.Ordinal);
        Assert.Contains("HomeCodeSuggestion.Visibility = Visibility.Collapsed", chat, StringComparison.Ordinal);
        Assert.Contains("AttachAudioButton.Visibility = Visibility.Collapsed", chat, StringComparison.Ordinal);
        Assert.Contains("VoiceModeButton.Visibility = Visibility.Collapsed", chat, StringComparison.Ordinal);
        Assert.Contains("ProfileSelectorScrollViewer.Visibility = Visibility.Collapsed", chat, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"DocumentsButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"SimpleModeModelPickerButton\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_filters_categories_search_and_complex_corporate_panels()
    {
        string settings = Read("src", "PaRuX.App", "Views", "SettingsView.xaml.cs");
        string corporate = Read("src", "PaRuX.App", "Views", "SettingsView.CorporateLayout.cs");
        string profile = Read("src", "PaRuX.App", "Views", "SettingsView.SetupProfile.cs");
        Assert.Contains("SettingsCategoryPolicy.VisibleCategories(", settings, StringComparison.Ordinal);
        Assert.Contains("AvailableSettingsCategories", settings, StringComparison.Ordinal);
        Assert.Contains("IsSettingsSectionHidden(element)", settings, StringComparison.Ordinal);
        Assert.Contains("Settings_Corporate_OpenModelHub_Button", corporate, StringComparison.Ordinal);
        Assert.Contains("Settings_CorporatePrivacy_Panel", corporate, StringComparison.Ordinal);
        Assert.Contains("SetupProfileCombo.Visibility = PaRuX.Contracts.CorporateMode.IsActive", profile, StringComparison.Ordinal);
        string mixed = Read("src", "PaRuX.App", "Views", "SettingsView.ProfileSections.cs");
        Assert.Contains("SettingsSectionVisibilityPolicy.IsVisible(", mixed, StringComparison.Ordinal);
        Assert.Contains("Settings_CorporateModels_Panel", mixed, StringComparison.Ordinal);
        Assert.Contains("Settings_CorporatePrivacy_Panel", mixed, StringComparison.Ordinal);
    }

    [Fact]
    public void Corporate_settings_offline_files_are_explicit_and_models_open_at_local_start()
    {
        string settings = Read("src", "PaRuX.App", "Views", "SettingsView.CorporateLayout.cs");
        string shell = Read("src", "PaRuX.App", "MainWindow.Workspaces.cs");
        Assert.DoesNotContain("The CPU engine is already ready", settings, StringComparison.Ordinal);
        Assert.Contains("Settings_Corporate_OfflineCheck_Button", settings, StringComparison.Ordinal);
        Assert.Contains("Settings_Corporate_OfflineCheck_Status", settings, StringComparison.Ordinal);
        int click = settings.IndexOf("check.Click +=", StringComparison.Ordinal);
        int inspect = settings.IndexOf("CorporateOfflineReadiness.Inspect(PaRuXDataRoot.Path)", StringComparison.Ordinal);
        int next = settings.IndexOf("panel.Unloaded +=", StringComparison.Ordinal);
        Assert.True(click >= 0 && inspect > click && next > inspect);
        Assert.Contains("App.MainWin?.ShowCorporateLocalModels()", settings, StringComparison.Ordinal);
        Assert.Contains("internal void ShowCorporateLocalModels()", shell, StringComparison.Ordinal);
        Assert.Contains("ModelHubPage.OnShownCorporateLocalModels();", shell, StringComparison.Ordinal);
    }

    [Fact]
    public void Corporate_offline_check_stays_single_flight_and_discards_retired_results()
    {
        string settings = Read("src", "PaRuX.App", "Views", "SettingsView.CorporateLayout.cs");
        string check = MethodSlice(settings, "check.Click +=", "panel.Children.Add(check);");
        AssertOrdered(check, "if (checking || VisibleRoot()", "checking = true", "check.IsEnabled = false",
            "await Task.Run", "CorporateOfflineReadiness.Inspect", "openedVisit == visit",
            "ReferenceEquals(root, VisibleRoot())", "checkStatus.Text = result", "else RetireCheck();", "finally", "checking = false", "check.IsEnabled = true");
        Assert.Contains("panel.Unloaded += (_, _) => RetireCheck();", check, StringComparison.Ordinal);
        Assert.Contains("if (panel.Visibility != Visibility.Visible) RetireCheck();", check, StringComparison.Ordinal);
        Assert.Contains("if (Visibility != Visibility.Visible) RetireCheck();", check, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(root, panel.XamlRoot)", settings, StringComparison.Ordinal);
    }

    [Fact]
    public void Corporate_home_is_generic_and_does_not_override_the_local_only_message_on_load()
    {
        string home = Read("src", "PaRuX.App", "Views", "ChatView.HomeLocalization.cs");
        Assert.Contains("bool corporate = PaRuX.Contracts.CorporateMode.IsActive;", home, StringComparison.Ordinal);
        Assert.Contains("Ask a question or work with approved documents.", home, StringComparison.Ordinal);
        Assert.Contains("distinguishing facts, assumptions and missing information", home, StringComparison.Ordinal);
        Assert.Contains("key facts, deadlines and items to verify", home, StringComparison.Ordinal);
    }

    [Fact]
    public void Document_query_and_mode_edits_retire_the_display_and_pending_search_without_widening_scope()
    {
        string search = Read("src", "PaRuX.App", "Views", "DocumentSearchView.cs");
        Assert.Contains("_query.TextChanged += (_, _) => InvalidateEditedSearch();", search, StringComparison.Ordinal);
        Assert.Contains("_mode.SelectionChanged += (_, _) => InvalidateEditedSearch();", search, StringComparison.Ordinal);
        string invalidate = search[search.IndexOf("private void InvalidateEditedSearch()", StringComparison.Ordinal)..
            search.IndexOf("private void SetSearchScope(", StringComparison.Ordinal)];
        Assert.Contains("CancelSearch();", invalidate, StringComparison.Ordinal);
        string cancel = MethodSlice(search, "private void CancelSearch()", "private void RetireDisplayedResults()");
        AssertOrdered(cancel, "RetireDisplayedResults();", "CancelPendingSearch();");
        string retire = MethodSlice(search, "private void RetireDisplayedResults()", "private void ApplyReturnedResultFilter()");
        AssertOrdered(retire, "_openFeedback.RetireResults();", "_displayedResults = null;",
            "_resultRows.Clear();", "_results.Children.Clear();");
        Assert.DoesNotContain("_selectedSearchSource", cancel + retire, StringComparison.Ordinal);
        Assert.DoesNotContain("_selectedSearchSource", invalidate, StringComparison.Ordinal);
        Assert.Contains("if (!ReferenceEquals(_activeSearch, search)) return;", search, StringComparison.Ordinal);
        string pending = MethodSlice(search, "private void CancelPendingSearch()", "private void HideSearchStop()");
        AssertOrdered(pending, "CancellationTokenSource? active = _activeSearch;", "_activeSearch = null;", "active?.Cancel();");
    }

    [Fact]
    public void Document_workspaces_are_responsive_scoped_and_draft_safe()
    {
        string search = Read("src", "PaRuX.App", "Views", "DocumentSearchView.cs");
        string chat = Read("src", "PaRuX.App", "Views", "ChatView.Documents.cs");
        string client = Read("src", "PaRuX.App", "Services", "KnowledgeClient.cs");
        Assert.Contains("DocSearch_SearchActions_Panel", search, StringComparison.Ordinal);
        Assert.Contains("DocSearch_FolderFilter_TextBox", search, StringComparison.Ordinal);
        Assert.Contains("DocSearch_NextFolderPage_Button", search, StringComparison.Ordinal);
        Assert.Contains("DocumentSourcePicker.Filter(", search, StringComparison.Ordinal);
        Assert.Contains("includeDisabled: true", search, StringComparison.Ordinal);
        Assert.Contains("page.Visible.Where(", search, StringComparison.Ordinal);
        Assert.Contains("_folderFilterDelay.Stop()", search, StringComparison.Ordinal);
        Assert.Contains("Disabled for Chat", search, StringComparison.Ordinal);
        Assert.Contains("SemaphoreSlim(4)", search, StringComparison.Ordinal);
        Assert.Contains("cached.Status.State is \"running\" or \"paused\"", search, StringComparison.Ordinal);
        Assert.Contains("var searchActions = new MediaOutputActionPanel();", search, StringComparison.Ordinal);
        AssertOrdered(search, "if (row.ActionState == st.State && row.ActionRevision == st.ControlRevision",
            "row.IndexReview == st.IndexReview && row.RunControlReview == st.RunControlReview",
            "row.IndexReviewCore == reviewedCore && row.CanReviewIssues == canReviewIssues) return;",
            "if (controlScopeChanged || row.ActionRevision != st.ControlRevision)", "row.StopPendingRevision = null;",
            "row.ActionRevision = st.ControlRevision;", "row.Actions.Children.Clear();");
        Assert.Contains("DocSearch_RemoveConfirm_Dialog", search, StringComparison.Ordinal);
        Assert.Contains("DocSearch_FolderProgress_", search, StringComparison.Ordinal);
        Assert.Contains("int? CurrentPage = null, int? TotalPages = null", client, StringComparison.Ordinal);
        Assert.Contains("Chat_Documents_Sources_Scroll", chat, StringComparison.Ordinal);
        Assert.Contains("Turning Documents on with no selection uses all enabled folders.", chat, StringComparison.Ordinal);
        Assert.Contains("Chat_Documents_SourceFilter_TextBox", chat, StringComparison.Ordinal);
        Assert.Contains("Chat_Documents_NextPage_Button", chat, StringComparison.Ordinal);
        Assert.Contains("DocumentSourcePicker.Filter(", chat, StringComparison.Ordinal);
        Assert.Contains("ChatDocumentScopeState.Prune(", chat, StringComparison.Ordinal);
        Assert.Contains("docs.OnHidden()", Read("src", "PaRuX.App", "MainWindow.LazyPages.cs"), StringComparison.Ordinal);
        Assert.Contains("!string.IsNullOrWhiteSpace(InputBox.Text)", chat, StringComparison.Ordinal);
        Assert.Contains("Chat_Documents_Skill_Summary", chat, StringComparison.Ordinal);
    }

    [Fact]
    public void Document_folder_removal_requires_the_current_confirmation_and_observed_source()
    {
        string search = Read("src", "PaRuX.App", "Views", "DocumentSearchView.cs");
        string hidden = MethodSlice(search, "public void OnHidden()", "private async Task RefreshFoldersAsync(");
        string refresh = MethodSlice(search, "private async Task RefreshFoldersAsync(", "private FolderRowUi FolderRow(");
        string review = MethodSlice(search, "private async Task ReviewFolderRemovalAsync(", "private async Task AddFolderAsync(");
        Assert.Contains("ReviewFolderRemovalAsync(row, id, source.FolderPath, source.AddedUtc)", search, StringComparison.Ordinal);
        AssertOrdered(hidden, "_shown = false;", "_retireFolderRemoval?.Invoke();");
        // 99f6cd5e3: the list is read into a local and published only while this visit still owns it.
        AssertOrdered(refresh, "if (!IsCurrent()", "_sources = observed;", "_recheckFolderRemoval?.Invoke();",
            "if (rowsChanged)", "_retireFolderRemoval?.Invoke();", "_rows.Clear();");
        Assert.Contains("!retired && _shown && IsLoaded", review, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(XamlRoot, root) && row.Container.IsLoaded", review, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(current, row)", review, StringComparison.Ordinal);
        Assert.Contains("string.Equals(item.Id, id, StringComparison.Ordinal)", review, StringComparison.Ordinal);
        Assert.Contains("string.Equals(match.FolderPath, path, StringComparison.Ordinal) && match.AddedUtc == addedUtc", review, StringComparison.Ordinal);
        AssertOrdered(review, "retired = true;", "if (showing) dialog.Hide();", "row.Container.Unloaded += rowUnloaded;",
            "await dialog.ShowAsync();", "if (choice != ContentDialogResult.Primary || !IsCurrent()) return;",
            "await RagClient.Current.RemoveSourceAsync(id,", "row.Container.Unloaded -= rowUnloaded;");
    }

    [Fact]
    public void Android_chat_only_discards_draft_after_successful_local_submission_admission()
    {
        string screen = Read("src", "PaRuX.Android", "app", "src", "main", "java", "com", "parux", "android", "ui", "chat", "ChatScreen.kt");
        string model = Read("src", "PaRuX.Android", "app", "src", "main", "java", "com", "parux", "android", "ui", "chat", "ChatViewModel.kt");
        // Visible copy moved to string resources in the Android localization pass.
        string copy = screen + Read("src", "PaRuX.Android", "app", "src", "main", "res", "values", "strings.xml");
        Assert.Contains("if (accepted)", screen, StringComparison.Ordinal);
        Assert.Contains("rememberSaveable { mutableStateOf(\"\") }", screen, StringComparison.Ordinal);
        Assert.Contains("localCore == null", screen, StringComparison.Ordinal);
        Assert.Contains("R.string.chat_not_connected", screen + model, StringComparison.Ordinal);
        Assert.Contains("your unsent text stays here", Read("src", "PaRuX.Android", "app", "src", "main", "res", "values", "strings.xml"), StringComparison.Ordinal);
        Assert.Contains("val localCoreConnection = container.client", model, StringComparison.Ordinal);
        Assert.Contains("isMutatingHistory = state.isMutatingHistory", screen, StringComparison.Ordinal);
        Assert.Contains("enabled = !isMutatingHistory && (text.isNotBlank() || hasAttachment)", screen, StringComparison.Ordinal);
        Assert.Contains("MAX_CHAT_IMAGE_BYTES = 8 * 1024 * 1024", screen, StringComparison.Ordinal);
        Assert.Contains("Search installed models", copy, StringComparison.Ordinal);
        Assert.Contains("MobileModelBrowsePolicy.browse(", screen, StringComparison.Ordinal);
        Assert.Contains("refine search", copy, StringComparison.Ordinal);
        Assert.Contains("preference.manualModelFileName.takeIf", screen, StringComparison.Ordinal);
        Assert.Contains("ByteArrayOutputStream()", screen, StringComparison.Ordinal);
        string draft = MethodSlice(screen, "val accepted = if (image == null)", "onStop = stopScope?.let");
        Assert.Matches(@"expectedChatId = composerChatId,\s*expectedIncognito = composerIncognito,\s*expectedSharedVisit = state\.sharedRoutingVisit\)\s*else viewModel\.sendPickedAttachmentMessage\(text, image, skillId\)\s*if \(accepted\) \{\s*composerText = """"\s*pendingImage = null\s*attachmentError = null\s*\}\s*\},\s*$", draft);
        string send = MethodSlice(model, "fun sendMessage(", "private fun enqueueChatTurn(");
        AssertOrdered(send, "expectedChatId: String? = null", "expectedIncognito: Boolean? = null",
            "): Boolean = enqueueChatTurn(text, image, oneShotSkillId, expectedChatId, expectedIncognito,",
            "expectedSharedVisit = expectedSharedVisit)");
        // c864dcb03: the visible Stop only stops the turn it was drawn for.
        AssertOrdered(model, "internal fun stopVisibleGeneration(", "!scope.isCurrent(_state.value, client)) return", "stopGeneration()");
        string admit = MethodSlice(model, "private fun enqueueChatTurn(", "internal fun startVoiceMode(");
        AssertOrdered(admit, "expectedChatId: String?", "expectedIncognito: Boolean?", "): Boolean {",
            "expectedChatId != null && expectedChatId != admitted.current.id",
            "expectedIncognito != null && expectedIncognito != admitted.incognito",
            "expectedSharedVisit != null && expectedSharedVisit !== admitted.sharedRoutingVisit) return false",
            "|| admitted.incognito && image != null) return false", "if (_state.value.gamingMode)",
            // 640f18f66: an ordinary turn is admitted only on the exact paired PC visit it was drawn for.
            "val route = if (admitted.incognito) null else readOrdinaryRoute()",
            "val client = if (admitted.incognito) currentPairedRoutingClient() else route?.client",
            "if (client == null || (if (admitted.incognito) !privatePairedVisit.admits(client) else ordinaryVisit == null))",
            "chatJob = viewModelScope.launch",
            "if (current.current.id != admitted.current.id || current.incognito != admitted.incognito) return@launch",
            "runChatTurn(text, image, oneShotSkillId,",
            "expectedClient = client, expectedOrdinaryVisit = ordinaryVisit,",
            // 0dfdb6369: the bounded private window travels with the exact admitted turn.
            "regeneration = regeneration,", "privateWindow = privateWindow)", "return true");
        string picker = MethodSlice(screen, "val imagePicker = rememberLauncherForActivityResult", "val microphonePermission");
        AssertOrdered(picker, "attachmentPicker.consume(viewModel::ownsAttachmentPickerScope", "uriToPendingImage(",
            "pendingImage = ScopedPendingChatImage(image, result.scope)");
        Assert.Contains("if (pickedAttachment != null && !ownsAttachmentPickerScope(pickedAttachment)) return@launch", admit, StringComparison.Ordinal);
        Assert.Contains("current = opened, attachmentComposerVisit = Any()", model, StringComparison.Ordinal);

        string turn = MethodSlice(model, "private suspend fun runChatTurn(", "events.collect { event ->");
        // 640f18f66, 0dfdb6369, d8693830d: each edition of the turn is bound to its own exact paired visit,
        // only an advertised capability sends privately, and only the reviewed enqueue reaches the network.
        AssertOrdered(turn, "if (expectedClient != null && client !== expectedClient) return null",
            "val incognito = before.incognito",
            "if (!incognito && (ordinaryRoute?.client !== client || !ordinaryPairedVisit.admits(ordinaryVisit, ordinaryRoute)))",
            "return null",
            "if (incognito && (privateWindow == null || image != null || !privatePairedVisit.admits(client) || currentPairedRoutingClient() !== client))",
            "return null",
            "val forcedSkillId = if (incognito) null else", "selectedProjectId.takeUnless { incognito }",
            "if (incognito) {", "client.api.health().incognitoChat", "ChatIncognitoCapability.SUPPORTED -> null",
            "if (refusal != null) {", "keepUnconfirmedTurn(container.appContext.getString(refusal))",
            "return null", "if (!selectedProjectId.isNullOrBlank())",
            "if (!voiceIsCurrent() || currentPairedRoutingClient() !== client || !stillOwnsVisibleTurn()",
            "sc.streamReviewed(request, conversation.id, selectedProjectId, incognito)",
            "container.enqueueForCurrentClient(client)",
            "if (!canEnqueue || !voiceIsCurrent() || !stillOwnsVisibleTurn()) false");
        Assert.DoesNotContain("sc.stream(request", model, StringComparison.Ordinal);
        string persist = MethodSlice(model, "private fun persistConfirmedTextTurn(", "client.api.saveConversation(");
        AssertOrdered(persist, "route?.client === client && ordinaryPairedVisit.admits(visit, route)",
            "!ownsOriginalRoute() || current.current.id != conversationId || current.incognito) return",
            "if (conversation.messages.isEmpty() || previous.historyCreation !== conversation.historyCreation) return",
            "historyPersistence.persist(", "canRefresh = { !_state.value.incognito }");

        string wire = Read("src", "PaRuX.Android", "app", "src", "main", "java", "com", "parux", "android",
            "core", "network", "ChatStreamClient.kt");
        string build = MethodSlice(wire, "internal fun buildRequest(", "fun stream(");
        AssertOrdered(build, "require(!incognito || request.model == \"local-default\" && request.messages.all { it.images.isEmpty() })",
            "encodeChatRequest(request, conversationId, projectId, incognito)",
            "if (incognito) \"/api/v1/chat/incognito/completions\" else \"/api/v1/chat/completions\"",
            ".url(endpoint.trimEnd('/') + path)", ".post(body)");
        // 0dfdb6369: the private body rewrite moved into the shared encoder used to size the window.
        string encode = Read("src", "PaRuX.Android", "app", "src", "main", "java", "com", "parux", "android",
            "core", "network", "IncognitoTextWindow.kt");
        AssertOrdered(encode, "internal fun encodeChatRequest(",
            "if (incognito) {", "fields.remove(\"skillId\")", "fields[\"incognito\"] = JsonPrimitive(true)",
            "fields[\"includeConversationHistory\"] = JsonPrimitive(false)",
            "conversationId?.takeUnless { incognito }", "projectId?.takeUnless { incognito }",
            "return JsonObject(fields).toString()");
        AssertOrdered(wire, "fun stream(", "streamCall(request, conversationId, projectId, incognito, null)",
            "internal fun streamReviewed(", "streamCall(request, conversationId, projectId, incognito, enqueueIfCurrent)",
            "private fun streamCall(", "okHttp.newCall(buildRequest(request, conversationId, projectId, incognito))");
    }

    [Fact]
    public void Standard_and_portable_chat_has_a_bounded_local_model_menu_and_full_search_browser()
    {
        string chat = Read("src", "PaRuX.App", "Views", "ChatView.SimpleMode.cs");
        Assert.Contains("ChatModelPickerPolicy.QuickLayout(", chat, StringComparison.Ordinal);
        Assert.Contains("Chat_SimpleMode_ModelPicker_BrowseAll", chat, StringComparison.Ordinal);
        Assert.Contains("Chat_ModelBrowser_Filter_TextBox", chat, StringComparison.Ordinal);
        Assert.Contains("Chat_ModelBrowser_Sort_Combo", chat, StringComparison.Ordinal);
        Assert.Contains("ChatModelBrowseSort.SmallestFileFirst", chat, StringComparison.Ordinal);
        Assert.Contains("ChatModelBrowseSort.MeasuredSpeedFirst", chat, StringComparison.Ordinal);
        Assert.Contains("Chat_ModelBrowser_Choices_List", chat, StringComparison.Ordinal);
        Assert.Contains("ChatModelPickerPolicy.Browse(_chatModelCatalog, query.Text, pageIndex, sort)", chat, StringComparison.Ordinal);
        Assert.Contains("await ApplyChatModelChoiceAsync(\"parux-manual:\" + file)", chat, StringComparison.Ordinal);
        Assert.Contains("DefaultButton = ContentDialogButton.Close", chat, StringComparison.Ordinal);
    }

    [Fact]
    public void Local_chat_daily_snapshots_are_verified_and_do_not_overwrite_existing_complete_data()
    {
        string history = Read("src", "PaRuX.App", "Services", "HistoryStore.cs");
        string safety = Read("src", "PaRuX.App", "Services", "HistoryBackupSafety.cs");
        Assert.Contains("HistoryBackupSafety.MostRecentUsableSnapshot(", history, StringComparison.Ordinal);
        Assert.Contains("catch (SqliteException ex) when (HistoryBackupSafety.IsCorruptionErrorCode(ex.SqliteErrorCode))", history, StringComparison.Ordinal);
        Assert.Contains("if (!RecoverDatabase()) throw;", history, StringComparison.Ordinal);
        int stage = history.IndexOf("HistoryBackupSafety.StageRecoverySnapshot(backup, staging);", StringComparison.Ordinal);
        int quarantine = history.IndexOf("File.Move(path, quarantine);", StringComparison.Ordinal);
        int promote = history.IndexOf("File.Move(staging, AppPaths.DatabaseFile, overwrite: false);", StringComparison.Ordinal);
        Assert.True(stage >= 0 && quarantine > stage && promote > quarantine,
            "Verify a standalone staging copy before quarantining the live files, then promote without overwrite.");
        Assert.DoesNotContain("File.Copy(backup, AppPaths.DatabaseFile", history, StringComparison.Ordinal);
        Assert.Contains("HistoryRecoveryProjection.Copy(original, copy);", safety, StringComparison.Ordinal);
        Assert.DoesNotContain("original.BackupDatabase(copy);", safety, StringComparison.Ordinal);
        Assert.Contains("!IsRecoverableSnapshot(targetPath) || !PositiveAbsence(targetPath + \"-wal\")", safety, StringComparison.Ordinal);
        Assert.Contains("modelMutationAttempted", Read("src", "PaRuX.Server", "GroupChatService.cs"), StringComparison.Ordinal);
        Assert.Contains("HistoryBackupSafety.CountRows(source) == 0", history, StringComparison.Ordinal);
        Assert.Contains("HistoryBackupSafety.PromoteSnapshot(staging, backup)", history, StringComparison.Ordinal);
        Assert.Contains("CreateDailyBackup(connection)", history, StringComparison.Ordinal);
        Assert.Contains("if (IsUsableSnapshot(destination)) return false;", safety, StringComparison.Ordinal);
        Assert.Contains("File.Replace(staging, destination, preserved, ignoreMetadataErrors: true)", safety, StringComparison.Ordinal);
    }

    [Fact]
    public void Standard_group_chat_shares_only_explicitly_pasted_bounded_context()
    {
        string settings = Read("src", "PaRuX.App", "Views", "SettingsView.xaml");
        string code = Read("src", "PaRuX.App", "Views", "SettingsView.xaml.cs");
        string service = Read("src", "PaRuX.Server", "GroupChatService.cs");
        Assert.Contains("x:Name=\"GroupChatSharedContextBox\"", settings, StringComparison.Ordinal);
        Assert.Contains("MaxLength=\"12000\"", settings, StringComparison.Ordinal);
        Assert.Contains("GroupChatSharedContextHint", settings, StringComparison.Ordinal);
        Assert.Contains("SharedContext = GroupChatSharedContextBox?.Text?.Trim()", code, StringComparison.Ordinal);
        Assert.Contains("NormalizeSharedContext(request.SharedContext)", service, StringComparison.Ordinal);
        Assert.Contains("BuildTurnPrompt(prompt, sharedContext, entry)", service, StringComparison.Ordinal);
        Assert.Contains("TryBuildVerdictAsync(prompt, sharedContext, turns, ct)", service, StringComparison.Ordinal);
        Assert.Contains("ValidateGroupPrompt(request.Prompt)", service, StringComparison.Ordinal);
        Assert.Contains("ValidateUniqueParticipants(resolved.Select(model => model.Path))", service, StringComparison.Ordinal);
        Assert.Contains("MaxLength=\"12000\" />", settings, StringComparison.Ordinal);
        Assert.Contains("Scegli modelli diversi", code, StringComparison.Ordinal);
        Assert.Contains("Truncate(turn.Response, MaxVerdictCharactersPerTurn)", service, StringComparison.Ordinal);
    }

    [Fact]
    public void Gallery_delete_is_constrained_to_explicit_output_folders_at_both_confirmation_steps()
    {
        string gallery = Read("src", "PaRuX.App", "Views", "MediaGalleryView.cs");
        string browser = Read("src", "PaRuX.App", "Services", "MediaGalleryBrowser.cs");
        string policy = Read("src", "PaRuX.App", "Services", "MediaGalleryDeletionPolicy.cs");
        Assert.Contains("IsEnabled = CanPermanentlyDelete(item)", gallery, StringComparison.Ordinal);
        Assert.Contains("AppPaths.GeneratedImagesDir, SettingsStore.Current.Data.GeneratedImagesFolder", gallery, StringComparison.Ordinal);
        Assert.Contains("AppPaths.GeneratedVideosDir, SettingsStore.Current.Data.GeneratedVideosFolder", gallery, StringComparison.Ordinal);
        Assert.Contains("if (!CanPermanentlyDelete(item))", gallery, StringComparison.Ordinal);
        Assert.Contains("MediaGalleryDeleteCoordinator", gallery, StringComparison.Ordinal);
        Assert.Contains("File.Delete(path)", gallery, StringComparison.Ordinal);
        Assert.Contains("MediaGalleryDeletionPolicy.CanDelete(item, generatedOutputFolders)", browser, StringComparison.Ordinal);
        Assert.Contains("HasReparsePointInAncestry", policy, StringComparison.Ordinal);
        string preview = Read("src", "PaRuX.App", "Services", "MediaGalleryPreviewPolicy.cs");
        Assert.Contains("public static bool TryGetLocalMediaPath", preview, StringComparison.Ordinal);
        Assert.Contains("if (!TryGetLocalMediaPath(item, out string full))", preview, StringComparison.Ordinal);
        Assert.Contains("MediaGalleryPreviewPolicy.TryGetLocalMediaPath(item, out string canonicalPath)", gallery, StringComparison.Ordinal);
        Assert.Contains("results.Add(item)", gallery, StringComparison.Ordinal);
        Assert.Contains("Path.TrimEndingDirectorySeparator(root)", policy, StringComparison.Ordinal);
        Assert.Contains("Path.TrimEndingDirectorySeparator(parent)", policy, StringComparison.Ordinal);
    }

    [Fact]
    public void Gallery_recovers_missing_and_incomplete_outputs_without_autostarting_jobs()
    {
        string gallery = Read("src", "PaRuX.App", "Views", "MediaGalleryView.cs");
        string preview = Read("src", "PaRuX.App", "Services", "MediaGalleryPreviewPolicy.cs");
        string recovery = Read("src", "PaRuX.App", "Services", "MediaGalleryOutputRecovery.cs");
        string create = Read("src", "PaRuX.App", "Views", "CreateWorkspaceView.Result.cs");

        Assert.Contains("MediaGalleryOutputRecovery.Inspect(item)", gallery, StringComparison.Ordinal);
        Assert.Contains("MediaGalleryOutputRecovery.Guidance(availability, italian)", gallery, StringComparison.Ordinal);
        Assert.Contains("MediaGallery_OutputRecovery_", gallery, StringComparison.Ordinal);
        Assert.Contains("MediaGallery_PreviewRecheck_Button", gallery, StringComparison.Ordinal);
        Assert.Contains("recheck.Click += (_, _) => RenderPreview()", gallery, StringComparison.Ordinal);
        Assert.Contains("ReleaseVideoPreview();", gallery, StringComparison.Ordinal);
        Assert.Contains("previewHost.Children.Clear()", gallery, StringComparison.Ordinal);
        Assert.Contains("if (state != MediaGalleryOutputState.Ready)", gallery, StringComparison.Ordinal);
        Assert.Contains("MediaGalleryOutputRecovery.IsGenerating(item?.Status)", preview, StringComparison.Ordinal);
        Assert.Contains("MediaGalleryOutputRecovery.IsGenerationStopped(item?.Status)", preview, StringComparison.Ordinal);
        Assert.Contains("new FileInfo(full).Length == 0", preview, StringComparison.Ordinal);
        Assert.Contains("MediaGalleryPreviewPolicy.HasOrdinaryMediaMetadata(full)", recovery, StringComparison.Ordinal);
        Assert.Contains("CorporatePackagePathObservation.InspectDirectoryChain(parent, readAttributes)", preview, StringComparison.Ordinal);
        Assert.Contains("DecodePixelWidth = 1280", create, StringComparison.Ordinal);
        Assert.Contains("Generated image preview is unavailable", create, StringComparison.Ordinal);
        Assert.Contains("Create_Result_PreviewVideo_Button", create, StringComparison.Ordinal);
        Assert.Contains("Create_Result_VideoPreview", create, StringComparison.Ordinal);
        Assert.Contains("_resultVideoPreviewButton.Click += (_, _) => OpenInlineVideoPreview()", create, StringComparison.Ordinal);
        Assert.Contains("!TryAdmitLocalMediaResult(path, IsVideoFile, out Uri? uri)", create, StringComparison.Ordinal);
        Assert.Contains("AutoPlay = false", create, StringComparison.Ordinal);
        Assert.Contains("ReleaseInlineVideoPreview()", create, StringComparison.Ordinal);
        Assert.Contains("_resultVideo.Source = null", create, StringComparison.Ordinal);
        string createView = Read("src", "PaRuX.App", "Views", "CreateWorkspaceView.cs");
        Assert.Contains("GamingManager.Current.StateChanged += OnCreateGamingStateChanged", createView, StringComparison.Ordinal);
        Assert.Contains("GamingManager.Current.StateChanged -= OnCreateGamingStateChanged", createView, StringComparison.Ordinal);
        Assert.Contains("ReleaseInlineVideoPreview();", createView, StringComparison.Ordinal);
    }

    [Fact]
    public void Gallery_video_thumbnails_are_bounded_cached_cancelable_and_gaming_safe()
    {
        string gallery = Read("src", "PaRuX.App", "Views", "MediaGalleryView.cs");
        string service = Read("src", "PaRuX.App", "Services", "MediaGalleryVideoThumbnailService.cs");
        string policy = Read("src", "PaRuX.App", "Services", "MediaGalleryVideoThumbnailPolicy.cs");
        Assert.Contains("foreach (MediaGalleryItem item in page.Visible)", gallery, StringComparison.Ordinal);
        Assert.Contains("_visibleVideoThumbnails.Add((item, thumbBox, videoStack))", gallery, StringComparison.Ordinal);
        Assert.Contains("image.Source = null", gallery, StringComparison.Ordinal);
        Assert.Contains("target.Host.Child = target.Placeholder", gallery, StringComparison.Ordinal);
        Assert.Contains("_thumbnailCts?.Cancel()", gallery, StringComparison.Ordinal);
        Assert.Contains("PopulateVideoThumbnailsAsync(_visibleVideoThumbnails.ToArray(), request)", gallery, StringComparison.Ordinal);
        Assert.Contains("MediaGalleryVideoThumbnailService.Current.GetOrCreateAsync(", gallery, StringComparison.Ordinal);
        Assert.Contains("GamingManager.Current.StateChanged += OnThumbnailGamingStateChanged", gallery, StringComparison.Ordinal);
        Assert.Contains("GamingManager.Current.StateChanged -= OnThumbnailGamingStateChanged", gallery, StringComparison.Ordinal);
        Assert.Contains("if (!ReferenceEquals(_thumbnailCts, request)", gallery, StringComparison.Ordinal);
        Assert.Contains("DecodePixelWidth = 320", gallery, StringComparison.Ordinal);
        Assert.Contains("thumbnail.ImageFailed", gallery, StringComparison.Ordinal);
        Assert.Contains("InvalidateDecodeFailureAsync(", gallery, StringComparison.Ordinal);
        Assert.Contains("thumbnail.Source = null", gallery, StringComparison.Ordinal);
        Assert.Contains("SemaphoreSlim _decoderGate = new(1, 1)", service, StringComparison.Ordinal);
        Assert.Contains("ThumbnailMode.VideosView", service, StringComparison.Ordinal);
        Assert.Contains("thumbnail.Type != ThumbnailType.Image", service, StringComparison.Ordinal);
        Assert.Contains("stream.Read(header, 0, header.Length)", service, StringComparison.Ordinal);
        Assert.Contains("MediaGalleryVideoThumbnailPolicy.TryGetImageExtension(header, out string extension)", service, StringComparison.Ordinal);
        Assert.Contains("MediaGalleryVideoThumbnailPolicy.MaxEncodedBytes", service, StringComparison.Ordinal);
        Assert.Contains("MediaGalleryVideoThumbnailPolicy.CacheKey(item, size, ticks)", service, StringComparison.Ordinal);
        Assert.Contains("File.Move(staging, destination, overwrite: true)", service, StringComparison.Ordinal);
        Assert.Contains("await Task.Run(() => TrimCache(gamingActive, ct), ct)", service, StringComparison.Ordinal);
        Assert.Contains("CacheMaintenanceInterval = TimeSpan.FromMinutes(15)", service, StringComparison.Ordinal);
        Assert.Contains("await MaintainCacheIfDueAsync(gamingActive, cancellationToken)", service, StringComparison.Ordinal);
        Assert.Contains("if (ct.IsCancellationRequested || gamingActive()) return;", service, StringComparison.Ordinal);
        Assert.Contains("MediaGalleryVideoThumbnailPolicy.MaxCacheEntries", service, StringComparison.Ordinal);
        Assert.Contains("MediaGalleryVideoThumbnailPolicy.MaxCacheBytes", service, StringComparison.Ordinal);
        Assert.Contains("thumbnail-cache", service, StringComparison.Ordinal);
        Assert.Contains("public async Task InvalidateDecodeFailureAsync(", service, StringComparison.Ordinal);
        Assert.Contains("TryGetOwnedCacheFile(", service, StringComparison.Ordinal);
        Assert.Contains("IsStagingFileName(item.Name)", service, StringComparison.Ordinal);
        Assert.Contains("IsStaleStaging(item.LastWriteTimeUtc, now)", service, StringComparison.Ordinal);
        Assert.Contains("private static bool IsCacheDirectorySafe()", service, StringComparison.Ordinal);
        Assert.Contains("File.GetAttributes(CacheDirectory) & FileAttributes.ReparsePoint", service, StringComparison.Ordinal);
        Assert.Contains("if (!IsCacheDirectorySafe()) return null;", service, StringComparison.Ordinal);
        Assert.Contains("item.Attributes & FileAttributes.ReparsePoint", service, StringComparison.Ordinal);
        string trim = service.Split("private static void TrimCache", StringSplitOptions.None)[1];
        Assert.True(trim.IndexOf("(item.Attributes & FileAttributes.ReparsePoint)", StringComparison.Ordinal)
            < trim.IndexOf("IsStaleStaging(item.LastWriteTimeUtc, now)", StringComparison.Ordinal));
        Assert.Contains("&& (f.Attributes & FileAttributes.ReparsePoint) == 0", trim, StringComparison.Ordinal);
        Assert.Contains("StagingLifetimeHours = 24", policy, StringComparison.Ordinal);
        Assert.Contains("MaxCacheEntries = 256", policy, StringComparison.Ordinal);
        Assert.Contains("MaxCacheBytes = 32L * 1024 * 1024", policy, StringComparison.Ordinal);
    }

    [Fact]
    public void Gallery_previews_are_local_on_demand_bounded_and_release_video_resources()
    {
        string gallery = Read("src", "PaRuX.App", "Views", "MediaGalleryView.cs");
        string admission = Read("src", "PaRuX.App", "Services", "MediaGalleryPreviewPolicy.cs");
        Assert.Contains("private async Task ShowDetailsAsync(MediaGalleryItem item, Button origin, int pageRevision)", gallery, StringComparison.Ordinal);
        Assert.Contains("MediaGalleryPreviewPolicy.KindFor(item)", gallery, StringComparison.Ordinal);
        Assert.Contains("MediaGallery_DetailImagePreview", gallery, StringComparison.Ordinal);
        Assert.Contains("MediaGallery_DetailVideoPreview", gallery, StringComparison.Ordinal);
        string previewButton = MethodSlice(gallery, "var detailsBtn = GalleryActionButton(", "var revealBtn");
        AssertOrdered(previewButton, "GalleryActionButton(T(\"Preview\", \"Anteprima\"))",
            "MediaGallery_ViewDetails_", "AutomationProperties.SetName(detailsBtn,",
            "detailsBtn.Click += async (_, _) => await ShowDetailsAsync(item, detailsBtn, previewPageRevision);", "actions.Children.Add(detailsBtn)");
        string actionButton = MethodSlice(gallery, "private static Button GalleryActionButton(string caption)",
            "private async Task ShowDetailsAsync");
        AssertOrdered(actionButton, "Content = new TextBlock { Text = caption", "AutomationProperties.SetName(button, caption);",
            "return button;");
        Assert.Contains("DecodePixelWidth = MediaGalleryPreviewPolicy.PreviewDecodeWidth", gallery, StringComparison.Ordinal);
        Assert.Contains("AutoPlay = false", gallery, StringComparison.Ordinal);
        Assert.Contains("GamingManager.Current.IsActive || LocalAiController.Current.IsGameActive()", gallery, StringComparison.Ordinal);
        Assert.Contains("GamingManager.Current.StateChanged += onGamingChange", gallery, StringComparison.Ordinal);
        Assert.Contains("GamingManager.Current.StateChanged -= onGamingChange", gallery, StringComparison.Ordinal);
        string details = MethodSlice(gallery, "private async Task ShowDetailsAsync(MediaGalleryItem item, Button origin, int pageRevision)",
            "private static bool CanPermanentlyDelete");
        string owns = MethodSlice(details, "bool OwnsPreviewVisit()", "void ReleaseImagePreview()");
        AssertOrdered(owns, "closed || !IsLoaded || !ReferenceEquals(XamlRoot, originRoot)",
            "if (!ReferenceEquals(node, expected)", "Visibility: not Visibility.Visible",
            "node = VisualTreeHelper.GetParent(expected)", "return node == null");
        string release = MethodSlice(details, "void ReleaseVideoPreview()", "void RetirePreview()");
        AssertOrdered(release, "Interlocked.Exchange(ref videoPlayer, null)", "element = previewPlayer",
            "previewPlayer = null", "if (previous == null) return", "previous.MediaFailed -= videoFailed",
            "videoFailed = null", "previous.Pause()", "previous.Source = null",
            "if (element != null) element.Source = null", "previous.Dispose()");
        string retire = MethodSlice(details, "void RetirePreview()", "void StopVideoForGaming()");
        AssertOrdered(retire, "if (closed) return", "closed = true", "ReleaseImagePreview()", "ReleaseVideoPreview()",
            "previewHost.Children.Clear()", "previewStatus.Text = string.Empty", "dialog.Content = null", "dialog.Hide()");
        string stopVideo = MethodSlice(details, "void StopVideoForGaming()", "void RenderPreview()");
        AssertOrdered(stopVideo, "ReleaseVideoPreview()", "previewHost.Children.Clear()", "previewStatus.Text = italian");
        string gaming = MethodSlice(details, "EventHandler onGamingChange", "var visibilityWatches");
        AssertOrdered(gaming, "if (!GamingManager.Current.IsActive && !LocalAiController.Current.IsGameActive()) return",
            "Volatile.Read(ref videoPlayer)", "if (player == null) return", "DispatcherQueue.TryEnqueue(() =>",
            "if (!OwnsPreviewVisit()) { RetirePreview(); return; }", "if (!ReferenceEquals(videoPlayer, player)) return",
            "StopVideoForGaming()");
        string decoder = MethodSlice(details, "videoFailed = (_, _) => DispatcherQueue.TryEnqueue", "player.MediaFailed += videoFailed");
        AssertOrdered(decoder, "if (!OwnsPreviewVisit()) { RetirePreview(); return; }",
            "if (!ReferenceEquals(videoPlayer, player)) return", "ReleaseVideoPreview()", "previewHost.Children.Clear()");
        AssertOrdered(details, "void OnOriginUnloaded(object sender, RoutedEventArgs args) => RetirePreview()",
            "GamingManager.Current.StateChanged += onGamingChange", "RegisterPropertyChangedCallback(UIElement.VisibilityProperty",
            "if (sender is UIElement { Visibility: not Visibility.Visible }) RetirePreview()",
            "framework.Unloaded += OnOriginUnloaded", "if (!OwnsPreviewVisit()) { RetirePreview(); return; }",
            "RenderPreview()", "if (OwnsPreviewVisit()) await dialog.ShowAsync()", "finally", "closed = true",
            "GamingManager.Current.StateChanged -= onGamingChange", "UnregisterPropertyChangedCallback",
            "framework.Unloaded -= OnOriginUnloaded", "ReleaseImagePreview()", "ReleaseVideoPreview()",
            "previewHost.Children.Clear()");
        Assert.Contains("Preview unavailable", gallery, StringComparison.Ordinal);
        Assert.Contains("!Path.IsPathFullyQualified(path)", admission, StringComparison.Ordinal);
        Assert.Contains("uri.IsUnc", admission, StringComparison.Ordinal);
        Assert.Contains("PreviewDecodeWidth = 960", admission, StringComparison.Ordinal);
    }

    [Fact]
    public void Standard_media_gallery_limits_thumbnail_memory_and_android_jobs_bound_inputs()
    {
        string gallery = Read("src", "PaRuX.App", "Views", "MediaGalleryView.cs");
        string policy = Read("src", "PaRuX.App", "Services", "MediaGalleryBrowser.cs");
        string media = Read("src", "PaRuX.App", "Services", "ChatMediaJobReconciler.cs");
        string phone = Read("src", "PaRuX.Android", "app", "src", "main", "java",
            "com", "parux", "android", "ui", "jobs", "JobsScreen.kt");

        Assert.Contains("MediaGalleryBrowser.Paginate(filtered, _pageIndex)", gallery, StringComparison.Ordinal);
        Assert.Contains("MediaGallery_PreviousPage_Button", gallery, StringComparison.Ordinal);
        Assert.Contains("MediaGallery_NextPage_Button", gallery, StringComparison.Ordinal);
        Assert.Contains("DecodePixelWidth = 320", gallery, StringComparison.Ordinal);
        Assert.Contains("for (int offset = 0; offset < artifacts.Length; offset += 4)", gallery, StringComparison.Ordinal);
        Assert.Contains("await Task.WhenAll(batch.Select(LoadArtifactAsync))", gallery, StringComparison.Ordinal);
        Assert.Contains("ct.ThrowIfCancellationRequested();", gallery, StringComparison.Ordinal);
        Assert.Contains("if (!ReferenceEquals(_refreshCts, request)) return;", gallery, StringComparison.Ordinal);
        Assert.Contains("await Task.Run(() =>", gallery, StringComparison.Ordinal);
        Assert.Contains("ScanDirectory(AppPaths.GeneratedImagesDir", gallery, StringComparison.Ordinal);
        Assert.DoesNotContain("Task.WhenAll(artifacts.Select(LoadArtifactAsync))", gallery, StringComparison.Ordinal);
        Assert.Contains("public const int PageSize = 24;", policy, StringComparison.Ordinal);
        Assert.Contains("case \"cancelling\":", media, StringComparison.Ordinal);
        Assert.Contains("job.EtaSeconds is > 0 and <= 86400", media, StringComparison.Ordinal);
        Assert.Contains("MAX_JOB_SOURCE_IMAGE_BYTES = 8 * 1024 * 1024", phone, StringComparison.Ordinal);
        Assert.Contains("while (true)", phone, StringComparison.Ordinal);
        Assert.Contains("imageError = e.message", phone, StringComparison.Ordinal);
        Assert.Contains("coerceIn(0f, 1f)", phone, StringComparison.Ordinal);
        Assert.Contains("onAccepted = { showCreateDialog = false }", phone, StringComparison.Ordinal);
        string phoneGallery = Read("src", "PaRuX.Android", "app", "src", "main", "java",
            "com", "parux", "android", "ui", "media", "MediaScreen.kt");
        foreach (string surface in new[] { phone, phoneGallery })
        {
            Assert.Contains("DisposableEffect(viewModel)", surface, StringComparison.Ordinal);
            Assert.Contains("val lease = viewModel.observeQueue(context.applicationContext)", surface, StringComparison.Ordinal);
            Assert.Contains("onDispose { viewModel.releaseQueue(lease) }", surface, StringComparison.Ordinal);
        }
        Assert.Contains("if (localCore == null)", phone, StringComparison.Ordinal);
        Assert.Contains("OwnedMediaTransport(owner.endpoint, owner.okHttp) { container.client.value === owner }",
            phoneGallery, StringComparison.Ordinal);
        string jobsModel = Read("src", "PaRuX.Android", "app", "src", "main", "java",
            "com", "parux", "android", "ui", "jobs", "JobsViewModel.kt");
        string owner = Read("src", "PaRuX.Android", "app", "src", "main", "java",
            "com", "parux", "android", "ui", "jobs", "JobsReadOwner.kt");
        Assert.Contains("val isSubmitting: Boolean", jobsModel, StringComparison.Ordinal);
        Assert.Contains("jobs.groupBy { it.id }.values.mapNotNull { it.singleOrNull() }", jobsModel, StringComparison.Ordinal);
        Assert.Contains("completionNotifications.newlyCompleted(unique)", jobsModel, StringComparison.Ordinal);
        Assert.DoesNotContain("completionNotifications.newlyCompleted(jobs)", jobsModel, StringComparison.Ordinal);
        Assert.Contains("if (!observers.remove(lease)) return", jobsModel, StringComparison.Ordinal);
        Assert.Contains("pollingJob?.cancel()", jobsModel, StringComparison.Ordinal);
        Assert.Contains("visible.remove(lease) && visible.isEmpty()", owner, StringComparison.Ordinal);
        Assert.Contains("createOwner.execute(attempt, ::createRoute,", jobsModel, StringComparison.Ordinal);
        Assert.Contains("onAccepted = onAccepted", jobsModel, StringComparison.Ordinal);
        string createOwner = Read("src", "PaRuX.Android", "app", "src", "main", "java",
            "com", "parux", "android", "ui", "jobs", "JobsCreateOwner.kt");
        Assert.Contains("return active === attempt && attempt.isFor(client, route)", createOwner, StringComparison.Ordinal);
        Assert.Contains("if (owns()) onAccepted()", createOwner, StringComparison.Ordinal);
    }

    [Fact]
    public void Advanced_chat_compare_supports_large_local_catalogues_without_massive_combo_boxes()
    {
        string comparison = Read("src", "PaRuX.App", "Views", "ChatView.ModelRouting.cs");
        Assert.Contains("ChatModelPickerPolicy.Browse(", comparison, StringComparison.Ordinal);
        Assert.Contains("Chat_QuickCompare_Search", comparison, StringComparison.Ordinal);
        Assert.Contains("Chat_QuickCompare_Choices", comparison, StringComparison.Ordinal);
        Assert.Contains("Chat_QuickCompare_PreviousPage", comparison, StringComparison.Ordinal);
        Assert.Contains("Chat_QuickCompare_NextPage", comparison, StringComparison.Ordinal);
        Assert.Contains("Chat_QuickCompare_SelectedModels", comparison, StringComparison.Ordinal);
        Assert.Contains("Chat_QuickCompare_Sort", comparison, StringComparison.Ordinal);
        Assert.Contains("models, search.Text, pageIndex, sort", comparison, StringComparison.Ordinal);
        Assert.Contains("ChatModelPickerPolicy.CanCompare(models, one, two)", comparison, StringComparison.Ordinal);
        Assert.Contains("ChatModelPickerPolicy.HasMeasuredSpeed(model)", comparison, StringComparison.Ordinal);
        Assert.DoesNotContain("foreach (ManagedModelInfo model in models)", comparison, StringComparison.Ordinal);
    }

    [Fact]
    public void Gaming_virtual_pad_identity_and_hotplug_require_live_complete_snapshot()
    {
        string host = Read("src", "PaRuX.App", "Services", "VirtualPadActivationController.cs");
        string raw = Read("src", "PaRuX.App", "Services", "WindowsRawGamepadSource.cs");
        string verifier = Read("src", "PaRuX.Server", "Orchestration", "Gaming",
            "Providers", "VirtualPad", "PadBinding.cs");
        Assert.Contains("WindowsRawGamepadSource.CountMatchingLiveIdentity(info)", host,
            StringComparison.Ordinal);
        Assert.Contains("RawGameController.RawGameControllers", raw, StringComparison.Ordinal);
        Assert.Contains("PadBindingVerifier.CountMatchingRawControllers(", raw,
            StringComparison.Ordinal);
        Assert.Contains("selectedPresent ? matches : 0", verifier, StringComparison.Ordinal);
        Assert.Contains("finally", host, StringComparison.Ordinal);
        Assert.Contains("Service.Status.Phase is not (VirtualPadPhase.Running or VirtualPadPhase.PausedRemoved)",
            host, StringComparison.Ordinal);
    }

    private static string Read(params string[] parts)
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        directory ??= new DirectoryInfo(Directory.GetCurrentDirectory());
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        if (directory == null) throw new DirectoryNotFoundException("PaRuX.sln missing.");
        return File.ReadAllText(Path.Combine(new[] { directory.FullName }.Concat(parts).ToArray()));
    }

    [Fact]
    public void First_run_automatic_setup_renders_Italian_recovery_without_changing_permissions()
    {
        string onboarding = Read("src", "PaRuX.App", "Views", "OnboardingView.AutoSetup.cs");
        string presenter = Read("src", "PaRuX.App", "Services", "OnboardingAutoSetupPresenter.cs");
        Assert.Contains("OnboardingAutoSetupPresenter.Present(snapshot.State,", onboarding, StringComparison.Ordinal);
        Assert.Contains("CurrentUICulture.TwoLetterISOLanguageName == \"it\"", onboarding, StringComparison.Ordinal);
        Assert.Contains("PresentItalian(state)", presenter, StringComparison.Ordinal);
        Assert.Contains("RuntimeRecoveryGuidance.Describe(message, italian: true)", presenter, StringComparison.Ordinal);
        Assert.Contains("AutoSetupPhase.NoModelFits => new AutoSetupViewModel(", presenter, StringComparison.Ordinal);
        Assert.Contains("PaRuX non forzerà il download", presenter, StringComparison.Ordinal);
    }

    [Fact]
    public void Local_ai_failure_recovery_is_shared_by_chat_settings_and_tray()
    {
        string runtime = Read("src", "PaRuX.App", "Services", "LocalAiController.cs");
        string chat = Read("src", "PaRuX.App", "Views", "ChatView.xaml.cs");
        string settings = Read("src", "PaRuX.App", "Views", "SettingsView.xaml.cs");
        string main = Read("src", "PaRuX.App", "MainWindow.xaml.cs");
        Assert.Contains("RuntimeRecoveryGuidance.Describe(r?.Message", runtime, StringComparison.Ordinal);
        Assert.Contains("CurrentUICulture.TwoLetterISOLanguageName == \"it\"", runtime, StringComparison.Ordinal);
        Assert.Contains("LocalAiController.FriendlyScriptError(result)", chat, StringComparison.Ordinal);
        Assert.Contains("LocalAiController.FriendlyScriptError(result)", settings, StringComparison.Ordinal);
        Assert.Contains("LocalAiController.FriendlyScriptError(result)", main, StringComparison.Ordinal);
    }

    [Fact]
    public void Model_hub_search_does_not_promote_an_unverified_balanced_file_to_default()
    {
        string hub = Read("src", "PaRuX.App", "Views", "ModelHubView.cs");
        string variants = Read("src", "PaRuX.App", "Views", "ModelHubView.Compact.cs");
        Assert.Contains("int preferred = fromFirstModelSetup", hub, StringComparison.Ordinal);
        Assert.Contains(": -1;", hub, StringComparison.Ordinal);
        Assert.Contains("quantAdvice.PreferredIndex is int advised", hub, StringComparison.Ordinal);
        Assert.Contains("!fromFirstModelSetup && !canReviewDefault && choices.Count > 0", hub, StringComparison.Ordinal);
        Assert.Contains("ModelHub_QuantAdvice_Text", hub, StringComparison.Ordinal);
        Assert.Contains("ReviewSearchVariantsAsync(repo, choices, preferred)", hub, StringComparison.Ordinal);
        Assert.Contains("_manuallyReviewedQuantByRepo.TryGetValue(repo.RepoId, out var manual)", hub, StringComparison.Ordinal);
        Assert.Contains("manual.FindCurrentOption(repo, choices) ?? -1", hub, StringComparison.Ordinal);
        Assert.Contains("pinnedOptionIndex: pinnedOptionIndex", hub, StringComparison.Ordinal);
        Assert.Contains("if (preferredIndex >= 0 && preferredIndex < picker.Items.Count)", variants, StringComparison.Ordinal);
        AssertOrdered(variants, "var item = picker.SelectedItem as ComboBoxItem;",
            "ModelQuantChoice? selected = item?.Tag as ModelQuantChoice;",
            "dialog.IsPrimaryButtonEnabled = selected?.Complete == true;",
            "picker.SelectionChanged += (_, _) => UpdateSelectionReview();", "UpdateSelectionReview();",
            "if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;",
            "if (picker.SelectedItem is not ComboBoxItem { Tag: ModelQuantChoice selectedChoice } || !selectedChoice.Complete) return;",
            "_manuallyReviewedQuantByRepo[repo.RepoId] =",
            "new ModelHubSplitSetPresentation.ReviewedQuantChoice(repo, selectedRepositoryRevision, selectedChoice);",
            "await ChooseQuantChoiceAsync(repo.RepoId, selectedChoice, selectedRepositoryRevision: selectedRepositoryRevision);");
    }

    [Fact]
    public void Model_hub_audio_capabilities_route_to_their_real_surfaces()
    {
        string discover = Read("src", "PaRuX.App", "Views", "ModelHubView.Discover.cs");
        string workspaces = Read("src", "PaRuX.App", "MainWindow.Workspaces.cs");
        string createTabs = Read("src", "PaRuX.App", "Views", "CreateWorkspaceView.Tabs.cs");
        string settings = Read("src", "PaRuX.App", "Views", "SettingsView.xaml.cs");
        string markup = Read("src", "PaRuX.App", "Views", "SettingsView.xaml");
        string policy = Read("src", "PaRuX.App", "Services", "ModelDiscoverPolicy.cs");

        Assert.Contains("\"audio:\" + group.CapabilityId + \":\"", discover, StringComparison.Ordinal);
        Assert.Contains("if (capability == ModelCapabilityIds.AudioMusic)", discover, StringComparison.Ordinal);
        Assert.Contains("App.MainWin?.ShowMusicCreate();", discover, StringComparison.Ordinal);
        Assert.Contains("ModelCapabilityIds.AudioSpeak or ModelCapabilityIds.AudioTranscribe", discover, StringComparison.Ordinal);
        Assert.Contains("App.MainWin?.ShowSpeechAudioSettings();", discover, StringComparison.Ordinal);
        Assert.Contains("public void ShowMusicCreate()", workspaces, StringComparison.Ordinal);
        Assert.Contains("createView.ShowMusicMode();", workspaces, StringComparison.Ordinal);
        Assert.Contains("public void ShowMusicMode()", createTabs, StringComparison.Ordinal);
        Assert.Contains("SelectMode(\"Music\")", createTabs, StringComparison.Ordinal);

        // A generic speech card keeps its existing category handoff; only an
        // exact local starter can pick one of the two new Settings anchors.
        Assert.Contains("ModelDiscoverPolicy.SpeechRouteFor(entry)", discover, StringComparison.Ordinal);
        Assert.Contains("ShowSpeechAudioSettings(speechRoute);", discover, StringComparison.Ordinal);
        Assert.Contains("SpeechDestination destination = ModelDiscoverPolicy.SpeechDestination.None", workspaces, StringComparison.Ordinal);
        Assert.Contains("if (FirstRunSetupScreenOpen) return;\n            ShowSettings();", workspaces, StringComparison.Ordinal);
        Assert.Contains("SettingsPageIfCreated is { Visibility: Visibility.Visible } page", workspaces, StringComparison.Ordinal);
        Assert.Contains("page.ShowSpeechAudioSection(destination);", workspaces, StringComparison.Ordinal);
        Assert.Contains("entry.Task == DiscoverTask.Audio && !entry.Online", policy, StringComparison.Ordinal);
        Assert.Contains("ModelCapabilityIds.AudioTranscribe + \":engine:parakeet-stt\" => SpeechDestination.TranscriptionFiles", policy, StringComparison.Ordinal);
        Assert.Contains("ModelCapabilityIds.AudioSpeak + \":engine:kokoro-tts\" => SpeechDestination.VoicePreview", policy, StringComparison.Ordinal);

        int start = settings.IndexOf("internal void ShowSpeechAudioSection(", StringComparison.Ordinal);
        int end = settings.IndexOf("private void SettingsCompactCategoryPicker_SelectionChanged", start, StringComparison.Ordinal);
        string section = settings[start..end];
        Assert.Contains("SelectSettingsCategory(\"Media Generation\")", section, StringComparison.Ordinal);
        Assert.Contains("TranscriptionFiles => SttSettingsHeading", section, StringComparison.Ordinal);
        Assert.Contains("VoicePreview => TtsSettingsHeading", section, StringComparison.Ordinal);
        Assert.Contains("if (heading is null) return;", section, StringComparison.Ordinal);
        Assert.Contains("request == _speechSettingsRequest && IsLoaded && Visibility == Visibility.Visible", section, StringComparison.Ordinal);
        Assert.Contains("_selectedSettingsCategory == \"Media Generation\"", section, StringComparison.Ordinal);
        Assert.Contains("heading.StartBringIntoView();", section, StringComparison.Ordinal);
        Assert.DoesNotContain("VerifyExistingAsync(", section, StringComparison.Ordinal);
        Assert.DoesNotContain("PickSingleFolderAsync(", section, StringComparison.Ordinal);
        Assert.DoesNotContain("TtsSpeak_Click(", section, StringComparison.Ordinal);
        Assert.DoesNotContain("StartGuidedAsync(", section, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"SttSettingsHeading\"", markup, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"TtsSettingsHeading\"", markup, StringComparison.Ordinal);
    }
    private static string MethodSlice(string source, string begin, string end)
    {
        int start = source.IndexOf(begin, StringComparison.Ordinal);
        Assert.True(start >= 0, "Missing section start: " + begin);
        int finish = source.IndexOf(end, start + begin.Length, StringComparison.Ordinal);
        Assert.True(finish > start, "Missing section end: " + end);
        return source[start..finish];
    }

    private static void AssertOrdered(string source, params string[] fragments)
    {
        int offset = 0;
        foreach (string fragment in fragments)
        {
            int match = source.IndexOf(fragment, offset, StringComparison.Ordinal);
            Assert.True(match >= 0, "Missing or out-of-order control: " + fragment);
            offset = match + fragment.Length;
        }
    }

}
