using System.Xml.Linq;
using Xunit;
using PaRuX.Services;

namespace PaRuX.Server.Tests;

public sealed class LocalSourceSettingsContractTests
{
    [Fact]
    public void Local_source_settings_do_not_describe_selection_as_provider_link_or_revoke()
    {
        XDocument settings = XDocument.Load(View("SettingsView.xaml"));
        XElement card = Assert.Single(settings.Descendants()
            .Where(node => (string?)node.Attribute("Tag") == "Your PC apps"));
        XElement description = Assert.Single(card.Descendants()
            .Where(node => ((string?)node.Attribute("Text"))?.StartsWith("Choose a local folder or file", StringComparison.Ordinal) == true));
        Assert.Contains("does not mean the files are available or have been read", (string)description.Attribute("Text")!);
        Assert.Contains("does not link an online account or revoke its permissions", (string)description.Attribute("Text")!);
        Assert.Contains("non collega un account online né ne revoca i permessi",
            Assert.Single(description.Attributes().Where(attribute => attribute.Name.LocalName == "Loc.ItText")).Value);

        string source = File.ReadAllText(View("SettingsView.DesktopIntegrations.cs"));
        Assert.Contains("status.Connected ? T(\"Local source selected\", \"Fonte locale selezionata\")", source);
        Assert.Contains("T(\"Selected path: \", \"Percorso selezionato: \") + status.ConnectedPath", source);
        Assert.Contains("T(\"  ·  Last read: \", \"  ·  Ultima lettura: \") + status.LastItemCount", source);
        Assert.Contains("T(\"Remove local selection\", \"Rimuovi selezione locale\")", source);
        Assert.DoesNotContain("T(\"Connected\", \"Collegata\")", source);
        Assert.DoesNotContain("T(\"Disconnect\", \"Disconnetti\")", source);
    }

    [Fact]
    public void Local_source_errors_use_fixed_operation_messages_without_disclosing_paths()
    {
        string source = File.ReadAllText(View("SettingsView.DesktopIntegrations.cs"));
        int end = source.IndexOf("private async Task RefreshDocumentOutputAsync()", StringComparison.Ordinal);
        Assert.True(end > 0);
        string localSources = source[..end];
        Assert.Contains("ShowLocalSourceFailure(\"Could not read the local source list.", localSources);
        Assert.Contains("ShowLocalSourceFailure(\"Could not confirm the local source selection.", localSources);
        Assert.Contains("ShowLocalSourceFailure(\"Could not confirm removal of the reviewed local selection.", localSources);
        Assert.Contains("ShowLocalSourceFailure(\"Could not open the local file or folder picker.", localSources);
        Assert.Contains("ShowLocalSourceFailure(\"Could not preview the reviewed local source.", localSources);
        Assert.Contains("Log.Write(english);", localSources);
        Assert.Contains("DesktopIntegrationsStatusText.Text = T(english, italian);", localSources);
        Assert.Contains("!string.IsNullOrWhiteSpace(status.LastError)", localSources);
        Assert.Contains("The last read of this source failed.", localSources);
        Assert.DoesNotContain("+ status.LastError", localSources);
        Assert.DoesNotContain("ex.Message", localSources);
        Assert.Contains("+ status.ConnectedPath", localSources);
        Assert.Contains("item.Excerpt", localSources);
    }

    [Fact]
    public void Local_source_views_reject_results_superseded_by_newer_scans_or_selection_mutations()
    {
        string source = File.ReadAllText(View("SettingsView.DesktopIntegrations.cs"));
        Assert.Contains("LocalSourceViewRevision.Refresh refresh = _localSourceView.BeginRefresh();", source);
        Assert.Contains("if (!IsCurrent() || PaRuXServerController.TryReadReviewedCoreIdentity() != core) return;\n                RenderDesktopIntegrations(statuses, refresh, core);", source);
        Assert.Contains("PreviewDesktopIntegrationAsync(id, previewRevision, status.DisplayName, rendered, preview)", source);
        Assert.Contains("_localSourceView.CanPreview(rendered) && IsLocalSourcePreviewVisible(origin)", source);
        Assert.Contains("if (!origin.IsEnabled || !IsCurrent() || !_localSourcePreviewsInFlight.Add(origin)) return;", source);
        Assert.Contains("finally { _localSourcePreviewsInFlight.Remove(origin); }", source);
        string preview = source[source.IndexOf("private async Task PreviewDesktopIntegrationAsync", StringComparison.Ordinal)
            ..source.IndexOf("private bool IsLocalSourcePreviewVisible", StringComparison.Ordinal)];
        Assert.DoesNotContain("origin.IsEnabled =", preview);
        Assert.Contains("if (IsCurrent()) await dialog.ShowAsync();", source);
        Assert.Contains("if (!IsCurrent()) return; // the response belongs to a prior local selection", source);
        foreach (string mutation in new[] { "ConnectReviewedSourceAsync(", "RemoveReviewedSelectionAsync(" })
        {
            int call = source.IndexOf(mutation, StringComparison.Ordinal);
            int start = source.LastIndexOf("private async Task", call, StringComparison.Ordinal);
            int end = source.IndexOf("private async Task", call, StringComparison.Ordinal);
            string method = source[start..end];
            Assert.Contains("_localSourceView.BeginMutation();", method);
            Assert.Equal(2, method.Split("_localSourceView.ObserveMutationResult();").Length - 1);
            Assert.Contains("_localSourceView.EndMutation();", method);
        }
    }

    [Fact]
    public void Local_preview_uses_only_the_reviewed_v2_receipt_before_rendering()
    {
        string view = View("SettingsView.DesktopIntegrations.cs");
        string source = File.ReadAllText(view);
        Assert.Contains("status.SelectionRevision is Guid previewRevision && previewRevision != Guid.Empty", source);
        int start = source.IndexOf("private async Task PreviewDesktopIntegrationAsync(", StringComparison.Ordinal);
        int end = source.IndexOf("finally { _localSourcePreviewsInFlight.Remove(origin); }", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string preview = source[start..end];
        int read = preview.IndexOf("PreviewAsync(id, revision, 15, CancellationToken.None)", StringComparison.Ordinal);
        int check = preview.IndexOf("if (!receipt.Matches(id, revision))", StringComparison.Ordinal);
        int use = preview.IndexOf("List<DesktopIntegrationItem> items = receipt.Items;", StringComparison.Ordinal);
        int display = preview.IndexOf("if (IsCurrent()) await dialog.ShowAsync();", StringComparison.Ordinal);
        Assert.True(read >= 0 && check > read && use > check && display > use);
        Assert.Contains("if (!receipt.Matches(id, revision))\n                    throw", preview);

        string app = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(view)!, ".."));
        string client = File.ReadAllText(Path.Combine(app, "Services", "DesktopIntegrationClient.cs"));
        Assert.Contains("SendAsync<LocalSourcePreviewReceipt>(HttpMethod.Get,", client);
        Assert.Contains("LocalSourcePreviewReceipt.Route.Replace", client);
        Assert.Contains("revision.ToString(\"D\")", client);
        Assert.DoesNotContain("/preview?limit=", client);
        Assert.Equal("/api/v2/connectors/local/{id}/selection/preview", PaRuX.Contracts.LocalSourcePreviewReceipt.Route);
    }

    [Fact]
    public void Local_removal_has_no_legacy_retry_and_requires_the_same_row_and_fresh_receipt()
    {
        string source = File.ReadAllText(View("SettingsView.DesktopIntegrations.cs"));
        Assert.Contains("!disconnect.IsLoaded || !_localSourceView.IsCurrent(rendered)", source);
        Assert.Contains("DisconnectDesktopIntegrationAsync(id, reviewed)", source);
        Assert.Contains("_localSourceView.IsCurrentSelection(mutation)", source);
        Assert.Contains("if (receipt.Matches(id, reviewed))", source);
        Assert.Contains("if (!removal.ConfirmsCurrentAbsence(statuses))", source);
        Assert.DoesNotContain("DesktopIntegrationClient.Current.DisconnectAsync", source);

        string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(View("SettingsView.DesktopIntegrations.cs"))!, "..", "..", ".."));
        string client = File.ReadAllText(Path.Combine(root, "src", "PaRuX.App", "Services", "DesktopIntegrationClient.cs"));
        Assert.Contains("new LocalSourceRemovalRequest(revision)", client);
        Assert.Contains("HttpMethod.Post, LocalSourceRemovalRequest.Route", client);
        Assert.DoesNotContain("DisconnectAsync", client);
    }

    [Fact]
    public async Task Earlier_scan_cannot_restore_selection_after_removal()
    {
        var revisions = new LocalSourceViewRevision();
        var delayed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool?> ReadAsync(Task<bool> result)
        {
            var revision = revisions.BeginRefresh();
            bool selected = await result;
            return revisions.IsCurrent(revision) ? selected : null;
        }
        Task<bool?> old = ReadAsync(delayed.Task);
        revisions.BeginMutation();
        // A scan started while removal is pending may still see old data.
        var duringRemoval = revisions.BeginRefresh();
        revisions.ObserveMutationResult();
        Assert.False(revisions.IsCurrent(duringRemoval));
        Assert.False(await ReadAsync(Task.FromResult(false)));
        revisions.EndMutation();
        delayed.SetResult(true);
        Assert.Null(await old);
    }

    [Fact]
    public async Task Preview_from_before_mutation_stays_invalid_after_mutation_finishes()
    {
        var revisions = new LocalSourceViewRevision();
        var first = revisions.BeginRefresh();
        Assert.True(revisions.CanPreview(first));
        var delayed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string?> PreviewAsync()
        {
            string item = await delayed.Task;
            return revisions.CanPreview(first) ? item : null;
        }
        Task<string?> previous = PreviewAsync();
        revisions.BeginMutation();
        Assert.False(revisions.CanPreview(first));
        Assert.False(revisions.CanPreview(revisions.BeginRefresh()));
        revisions.ObserveMutationResult();
        revisions.EndMutation();
        Assert.True(revisions.CanPreview(revisions.BeginRefresh()));
        delayed.SetResult("synthetic previous item");
        Assert.Null(await previous);
    }

    [Fact]
    public async Task A_new_scan_retires_the_reviewed_row_before_it_can_start_or_publish_preview()
    {
        var revisions = new LocalSourceViewRevision();
        var rendered = revisions.BeginRefresh();
        var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        async Task<string?> PreviewAsync(LocalSourceViewRevision.Refresh row, Task<string> items)
        {
            if (!revisions.CanPreview(row)) return null;
            reads++;
            string result = await items;
            return revisions.CanPreview(row) ? result : null;
        }

        Task<string?> pending = PreviewAsync(rendered, response.Task);
        var replacement = revisions.BeginRefresh();
        Assert.Null(await PreviewAsync(rendered, Task.FromResult("replacement source")));
        Assert.Equal(1, reads);
        response.SetResult("retired preview");
        Assert.Null(await pending);
        Assert.Equal("replacement source", await PreviewAsync(replacement, Task.FromResult("replacement source")));
        Assert.Equal(2, reads);
    }

    [Theory]
    [InlineData("current", true)]
    [InlineData("cancelled picker", false)]
    [InlineData("blank path", false)]
    [InlineData("relative path", false)]
    [InlineData("replacement Core", false)]
    [InlineData("new row", false)]
    [InlineData("hidden row", false)]
    [InlineData("left and revisited", false)]
    [InlineData("prior mutation", false)]
    public async Task Source_picker_can_apply_only_the_original_visible_peer_row_and_explicit_path(string state, bool applies)
    {
        var view = new LocalSourceViewRevision();
        var rendered = view.BeginRefresh();
        var picker = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewedPeer = new object();
        object currentPeer = reviewedPeer;
        bool visible = true;
        string legitimate = Path.GetFullPath("synthetic notes");
        var sent = new List<string>();

        Task<bool> pending = LocalSourceViewRevision.WithCurrentConnectionPathAsync(
            () => view.CanPreview(rendered) && visible && ReferenceEquals(currentPeer, reviewedPeer),
            () => picker.Task,
            path => { sent.Add(path); return Task.CompletedTask; });

        switch (state)
        {
            case "replacement Core": currentPeer = new object(); break;
            case "new row": view.BeginRefresh(); break;
            case "hidden row": visible = false; break;
            case "left and revisited": view.Retire(); view.BeginRefresh(); break;
            case "prior mutation": view.BeginMutation(); view.EndMutation(); break;
        }
        picker.SetResult(state switch { "cancelled picker" => null, "blank path" => "  ",
            "relative path" => "notes", _ => legitimate });
        Assert.Equal(applies, await pending);
        if (applies) Assert.Equal(legitimate, Assert.Single(sent)); else Assert.Empty(sent);
    }

    [Fact]
    public void Existing_local_lane_uses_exact_paths_and_the_already_running_reviewed_peer_only()
    {
        string view = View("SettingsView.DesktopIntegrations.cs");
        string source = File.ReadAllText(view);
        Assert.Contains("GetReviewedStatusesAsync(core, CancellationToken.None)", source);
        Assert.Contains("RenderDesktopIntegrations(statuses, refresh, core);", source);
        Assert.Contains("() => Task.FromResult<string?>(detectedPath)", source);
        Assert.Contains("WithCurrentConnectionPathAsync(IsCurrent, acquirePath,", source);
        Assert.Contains("ConnectDesktopIntegrationAsync(id, path, expected, core, rendered, origin)", source);
        Assert.Contains("TryRead(status.ReviewedConnectPrecondition, out var expected)", source);
        Assert.Contains("expected.RequiresAbsence && status.SelectionRevision is null", source);
        Assert.DoesNotContain("ConnectDesktopIntegrationAsync(id, null)", source);
        string settings = File.ReadAllText(View("SettingsView.xaml.cs"));
        Assert.Contains("category != \"Your PC apps\") _localSourceView.Retire();", settings);
        string client = File.ReadAllText(Path.Combine(Path.GetDirectoryName(view)!, "..", "Services", "DesktopIntegrationClient.cs"));
        string reviewed = client[client.IndexOf("private static async Task<T> SendReviewedSourceAsync", StringComparison.Ordinal)
            ..client.IndexOf("public Task<LocalSourceRemovalReceipt>", StringComparison.Ordinal)];
        Assert.Contains("ownsSelection()", reviewed);
        Assert.Contains("TryReadReviewedCoreIdentity() == core", reviewed);
        Assert.Contains("allowUnattestedWhenPlatformUnsupported: false", reviewed);
        Assert.Contains("core.OwnerToken", reviewed);
        Assert.Contains("request.Headers.Add(LocalSourceConnectPrecondition.Header, reviewed.Encode())", reviewed);
        Assert.DoesNotContain("EnsureRunningAsync", reviewed);
        Assert.Single(reviewed.Split("client.SendAsync(request, ct)").Skip(1));
    }

    [Fact]
    public void Reviewed_connect_headers_are_parsed_before_the_only_legacy_route_branch()
    {
        string path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(View("SettingsView.DesktopIntegrations.cs"))!,
            "..", "..", "PaRuX.Server", "Program.cs"));
        string source = File.ReadAllText(path);
        const string route = "app.MapPost(\"/api/v1/desktop/integrations/{id}/connect\"";
        int start = source.IndexOf(route, StringComparison.Ordinal);
        Assert.True(start >= 0);
        var block = source[start..source.IndexOf("app.MapDelete", start, StringComparison.Ordinal)];
        Assert.Single(source.Split(route).Skip(1));
        Assert.Contains("if (!IsDesktopOwner(context))", block);
        Assert.Contains("reviewed.Count != 1 || !LocalSourceConnectPrecondition.TryRead(reviewed[0]", block);
        Assert.Contains("ConnectReviewedSelection(id, request?.Path, expected)", block);
        Assert.Contains("Results.Conflict", block);
        Assert.True(block.IndexOf("ConnectReviewedSelection", StringComparison.Ordinal)
            < block.IndexOf("desktop.Connect(id, request?.Path)", StringComparison.Ordinal));
    }

    private static string View(string file)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", file);
            if (File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")) && File.Exists(path)) return path;
        }
        throw new DirectoryNotFoundException("PaRuX checkout not found.");
    }
}
