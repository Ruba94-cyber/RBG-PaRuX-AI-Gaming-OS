using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatRoutingPreferenceStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "parux-chat-routing-root-" + Guid.NewGuid().ToString("N"));
    private readonly string _models = Path.Combine(
        Path.GetTempPath(), "parux-chat-routing-models-" + Guid.NewGuid().ToString("N"));

    public ChatRoutingPreferenceStoreTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_models);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
        try { Directory.Delete(_models, recursive: true); } catch { }
    }

    [Fact]
    public void Automatic_observation_survives_no_op_but_not_profile_change_and_restore()
    {
        var before = Assert.IsType<ChatRoutingPreferenceStore.ObservedAutomaticPreference>(
            ChatRoutingPreferenceStore.ObserveAutomaticPreference(out bool manual, _root));
        Assert.False(manual);
        void Set(string profile) => ChatRoutingPreferenceStore.Set(
            new SetChatRoutingPreferenceRequest { Mode = RouteMode.Auto, AutoProfile = profile }, _root, _models);
        Set(AutoIntelligenceProfile.Balanced);
        Assert.Same(before, ChatRoutingPreferenceStore.ObserveAutomaticPreference(out _, _root));
        Set(AutoIntelligenceProfile.Responsive);
        Set(AutoIntelligenceProfile.Balanced);
        var restored = Assert.IsType<ChatRoutingPreferenceStore.ObservedAutomaticPreference>(
            ChatRoutingPreferenceStore.ObserveAutomaticPreference(out _, _root));
        Assert.Equal(before.Profile, restored.Profile);
        Assert.NotSame(before, restored);
    }

    [Fact]
    public void Automatic_observation_is_retired_by_a_round_trip_through_manual()
    {
        const string model = "managed.gguf";
        File.WriteAllText(Path.Combine(_models, model), "test");
        var before = ChatRoutingPreferenceStore.ObserveAutomaticPreference(out _, _root);
        ChatRoutingPreferenceStore.Set(new SetChatRoutingPreferenceRequest
            { Mode = RouteMode.Manual, ManualModelFileName = model }, _root, _models);
        ChatRoutingPreferenceStore.Set(new SetChatRoutingPreferenceRequest
            { Mode = RouteMode.Auto, AutoProfile = AutoIntelligenceProfile.Balanced }, _root, _models);
        var restored = ChatRoutingPreferenceStore.ObserveAutomaticPreference(out bool manual, _root);
        Assert.False(manual);
        Assert.NotNull(restored);
        Assert.NotSame(before, restored);
    }

    [Fact]
    public void Default_is_balanced_auto_without_creating_a_file()
    {
        ChatRoutingPreferenceDto preference = ChatRoutingPreferenceStore.GetDto(_root);

        Assert.Equal(RouteMode.Auto, preference.Mode);
        Assert.Equal(AutoIntelligenceProfile.Balanced, preference.AutoProfile);
        Assert.Null(preference.ManualModelFileName);
        Assert.Equal("parux-auto:balanced", preference.Selector);
        Assert.False(File.Exists(Path.Combine(_root, "chat-model-routing.json")));
    }

    [Fact]
    public void Manual_lock_is_exact_persistent_and_local_default_does_not_reset_it()
    {
        const string fileName = "Qwen-27B-IQ4_XS.gguf";
        File.WriteAllText(Path.Combine(_models, fileName), "test");

        ChatRoutingPreferenceDto selected = ChatRoutingPreferenceStore.Set(
            new SetChatRoutingPreferenceRequest
            {
                Mode = RouteMode.Manual,
                ManualModelFileName = fileName
            }, _root, _models);

        Assert.Equal(RouteMode.Manual, selected.Mode);
        Assert.Equal(fileName, selected.ManualModelFileName);
        Assert.Equal("parux-manual:" + fileName, selected.Selector);

        ChatRoutingPreferenceStore.Preference legacy =
            ChatRoutingPreferenceStore.ResolveAndPersist("local-default", _root, _models);
        Assert.Equal(RouteMode.Manual, legacy.Mode);
        Assert.Equal(fileName, legacy.ManualModelFileName);

        ChatRoutingPreferenceDto reloaded = ChatRoutingPreferenceStore.GetDto(_root);
        Assert.Equal("parux-manual:" + fileName, reloaded.Selector);
    }

    [Fact]
    public void Returning_to_auto_explicitly_releases_the_manual_lock()
    {
        const string fileName = "Qwen-27B.gguf";
        File.WriteAllText(Path.Combine(_models, fileName), "test");
        ChatRoutingPreferenceStore.Set(new SetChatRoutingPreferenceRequest
        {
            Mode = RouteMode.Manual,
            ManualModelFileName = fileName
        }, _root, _models);

        ChatRoutingPreferenceDto auto = ChatRoutingPreferenceStore.Set(
            new SetChatRoutingPreferenceRequest
            {
                Mode = RouteMode.Auto,
                AutoProfile = AutoIntelligenceProfile.MaxIntelligence
            }, _root, _models);

        Assert.Equal(RouteMode.Auto, auto.Mode);
        Assert.Equal(AutoIntelligenceProfile.MaxIntelligence, auto.AutoProfile);
        Assert.Null(auto.ManualModelFileName);
        Assert.Equal("parux-auto:max_intelligence", auto.Selector);
    }

    [Fact]
    public void Manual_lock_rejects_missing_model_and_path_traversal()
    {
        Assert.Throws<FileNotFoundException>(() => ChatRoutingPreferenceStore.Set(
            new SetChatRoutingPreferenceRequest
            {
                Mode = RouteMode.Manual,
                ManualModelFileName = "missing.gguf"
            }, _root, _models));

        Assert.Throws<InvalidDataException>(() => ChatRoutingPreferenceStore.Set(
            new SetChatRoutingPreferenceRequest
            {
                Mode = RouteMode.Manual,
                ManualModelFileName = "..\\outside.gguf"
            }, _root, _models));
    }

    [Fact]
    public void Auto_profile_rejects_unknown_values_instead_of_silently_normalizing_them()
    {
        Assert.Throws<InvalidDataException>(() => ChatRoutingPreferenceStore.Set(
            new SetChatRoutingPreferenceRequest
            {
                Mode = RouteMode.Auto,
                AutoProfile = "turbo-magic"
            }, _root, _models));
    }

    [Fact]
    public void Reviewed_local_use_persists_only_the_exact_observed_model()
    {
        const string fileName = "Reviewed-Qwen-7B.gguf";
        var file = WriteFixture(fileName);
        var selected = ChatRoutingPreferenceStore.SetReviewedLocalModel(
            new(fileName, file.Length, file.LastWriteTimeUtc), _root, _models);
        Assert.Equal(RouteMode.Manual, selected.Mode);
        Assert.Equal(fileName, selected.ManualModelFileName);
        Assert.Equal("parux-manual:" + fileName, ChatRoutingPreferenceStore.GetDto(_root).Selector);
        Assert.Equal("fixture", File.ReadAllText(file.FullName));
    }

    [Fact]
    public void Only_the_reviewed_writer_can_issue_a_selection_witness()
    {
        var file = WriteFixture("known.gguf");
        ChatRoutingPreferenceStore.Set(new SetChatRoutingPreferenceRequest
        {
            Mode = RouteMode.Manual,
            ManualModelFileName = file.Name
        }, _root, _models);
        Assert.Null(ChatRoutingPreferenceStore.ObserveReviewedLocalSelection(_root, _models));

        var review = new ReviewedLocalChatModel(file.Name, file.Length, file.LastWriteTimeUtc);
        ChatRoutingPreferenceStore.SetReviewedLocalModel(review, _root, _models);
        var witness = ChatRoutingPreferenceStore.ObserveReviewedLocalSelection(_root, _models);
        Assert.NotNull(witness);
        Assert.Equal(review, witness.Review);
        Assert.Equal("parux-manual:known.gguf", ChatRoutingPreferenceStore.GetDto(_root).Selector);
        Assert.Same(witness, ChatRoutingPreferenceStore.ObserveReviewedLocalSelection(_root, _models));
        Assert.Null(ChatRoutingPreferenceStore.ObserveReviewedLocalSelection(_root, _root));

        ChatRoutingPreferenceStore.SetReviewedLocalModel(review, _root, _models);
        Assert.NotSame(witness, ChatRoutingPreferenceStore.ObserveReviewedLocalSelection(_root, _models));
    }

    [Theory]
    [InlineData("same-pin-write")]
    [InlineData("auto-then-legacy")]
    [InlineData("changed-leaf")]
    [InlineData("missing-sidecar")]
    [InlineData("restore-same-basename")]
    [InlineData("restore-missing-mirror")]
    [InlineData("contradictory-mirror")]
    public void Reviewed_witness_does_not_reappear_from_the_same_basename(string change)
    {
        var file = WriteFixture("known.gguf");
        var review = new ReviewedLocalChatModel(file.Name, file.Length, file.LastWriteTimeUtc);
        ChatRoutingPreferenceStore.SetReviewedLocalModel(review, _root, _models);
        Assert.NotNull(ChatRoutingPreferenceStore.ObserveReviewedLocalSelection(_root, _models));
        switch (change)
        {
            case "auto-then-legacy":
                ChatRoutingPreferenceStore.Set(new SetChatRoutingPreferenceRequest { Mode = RouteMode.Auto }, _root, _models);
                ChatRoutingPreferenceStore.ResolveAndPersist("parux-manual:" + file.Name, _root, _models);
                break;
            case "same-pin-write":
                ChatRoutingPreferenceStore.Set(new SetChatRoutingPreferenceRequest
                {
                    Mode = RouteMode.Manual, ManualModelFileName = file.Name
                }, _root, _models);
                break;
            case "changed-leaf":
                File.SetLastWriteTimeUtc(file.FullName, review.LastWriteUtc.AddMinutes(2));
                break;
            case "missing-sidecar":
                File.Delete(Path.Combine(_root, "chat-model-routing.json"));
                break;
            case "restore-same-basename":
                File.Delete(Path.Combine(_root, "chat-model-routing.json"));
                Assert.Equal(RouteMode.Manual, ChatRoutingPreferenceStore.Get(_root).Mode);
                Assert.True(File.Exists(Path.Combine(_root, "chat-model-routing.json")));
                break;
            case "restore-missing-mirror":
                File.Delete(Path.Combine(_root, "settings.json"));
                Assert.Equal(RouteMode.Manual, ChatRoutingPreferenceStore.Get(_root).Mode);
                Assert.True(File.Exists(Path.Combine(_root, "settings.json")));
                break;
            case "contradictory-mirror":
                RoutingBackupMirror.WritePreference("parux-auto:balanced", AutoIntelligenceProfile.Balanced, _root);
                break;
        }
        Assert.Null(ChatRoutingPreferenceStore.ObserveReviewedLocalSelection(_root, _models));

        File.SetLastWriteTimeUtc(file.FullName, review.LastWriteUtc);
        ChatRoutingPreferenceStore.Set(new SetChatRoutingPreferenceRequest
        {
            Mode = RouteMode.Manual, ManualModelFileName = file.Name
        }, _root, _models);
        Assert.Null(ChatRoutingPreferenceStore.ObserveReviewedLocalSelection(_root, _models));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Redirected_library_or_ancestor_cannot_replace_the_reviewed_manual_choice(bool aboveLibrary)
    {
        if (!OperatingSystem.IsLinux()) return; // Native reparse/provider acceptance is separate.
        SaveIncumbent();
        string destination = aboveLibrary ? Path.Combine(_models, "nested") : _models;
        Directory.CreateDirectory(destination);
        var file = new FileInfo(Path.Combine(destination, "known.gguf"));
        File.WriteAllText(file.FullName, "fixture");
        string link = Path.Combine(_root, "library-link");
        Directory.CreateSymbolicLink(link, _models);
        string offered = aboveLibrary ? Path.Combine(link, "nested") : link;
        var review = new ReviewedLocalChatModel(file.Name, file.Length, file.LastWriteTimeUtc);

        Assert.Throws<ReviewedLocalChatModelChangedException>(() =>
            ChatRoutingPreferenceStore.SetReviewedLocalModel(review, _root, offered));
        Assert.Equal("parux-manual:incumbent.gguf", ChatRoutingPreferenceStore.GetDto(_root).Selector);
        Assert.Null(ChatRoutingPreferenceStore.ObserveReviewedLocalSelection(_root, offered));
    }

    [Fact]
    public void Selection_witness_expires_if_a_library_ancestor_becomes_redirected()
    {
        if (!OperatingSystem.IsLinux()) return;
        string former = Path.Combine(_models, "ordinary");
        string nested = Path.Combine(former, "nested");
        Directory.CreateDirectory(nested);
        var file = new FileInfo(Path.Combine(nested, "known.gguf"));
        File.WriteAllText(file.FullName, "fixture");
        var review = new ReviewedLocalChatModel(file.Name, file.Length, file.LastWriteTimeUtc);
        ChatRoutingPreferenceStore.SetReviewedLocalModel(review, _root, nested);
        Assert.NotNull(ChatRoutingPreferenceStore.ObserveReviewedLocalSelection(_root, nested));

        string moved = Path.Combine(_models, "relocated");
        Directory.Move(former, moved);
        Directory.CreateSymbolicLink(former, moved);
        Assert.Null(ChatRoutingPreferenceStore.ObserveReviewedLocalSelection(_root, nested));
        Assert.Equal("parux-manual:known.gguf", ChatRoutingPreferenceStore.GetDto(_root).Selector);
    }

    [Theory]
    [InlineData("size")]
    [InlineData("time")]
    [InlineData("missing")]
    [InlineData("spelling")]
    public void Changed_or_unavailable_review_does_not_replace_the_previous_manual_choice(string change)
    {
        SaveIncumbent();
        const string name = "Reviewed-Qwen-7B.gguf";
        var file = WriteFixture(name);
        string reviewedName = change == "spelling" ? name.ToUpperInvariant() : name;
        var review = new ReviewedLocalChatModel(reviewedName, file.Length, file.LastWriteTimeUtc);
        switch (change)
        {
            case "size":
                File.AppendAllText(file.FullName, "-changed");
                File.SetLastWriteTimeUtc(file.FullName, review.LastWriteUtc);
                break;
            case "time": File.SetLastWriteTimeUtc(file.FullName, review.LastWriteUtc.AddMinutes(2)); break;
            case "missing": File.Delete(file.FullName); break;
        }

        Assert.Throws<ReviewedLocalChatModelChangedException>(() =>
            ChatRoutingPreferenceStore.SetReviewedLocalModel(review, _root, _models));
        Assert.Equal("parux-manual:incumbent.gguf", ChatRoutingPreferenceStore.GetDto(_root).Selector);
    }

    [Theory]
    [InlineData("reviewed-00001-of-00002.gguf")]
    [InlineData("mmproj-fixture.gguf")]
    [InlineData("model-draft-Q4_K_M.gguf")]
    [InlineData("mtp-qwen-Q4_K_M.gguf")]
    [InlineData("../reviewed.gguf")]
    public void Reviewed_single_file_route_does_not_accept_other_file_kinds_or_paths(string name)
    {
        SaveIncumbent();
        FileInfo? file = !name.Contains('/') ? WriteFixture(name) : null;
        Assert.Throws<InvalidDataException>(() => ChatRoutingPreferenceStore.SetReviewedLocalModel(
            new(name, file?.Length ?? 7, file?.LastWriteTimeUtc ?? DateTime.UtcNow), _root, _models));
        Assert.Equal("parux-manual:incumbent.gguf", ChatRoutingPreferenceStore.GetDto(_root).Selector);
    }

    [Theory]
    [InlineData("spelling")]
    [InlineData("symlink")]
    public void Reviewed_route_refuses_case_ambiguous_or_redirected_leaves(string scenario)
    {
        if (!OperatingSystem.IsLinux()) return; // Windows NTFS and profile acceptance is separate.
        SaveIncumbent();
        const string name = "Reviewed.gguf";
        string path = Path.Combine(_models, name);
        if (scenario == "spelling")
        {
            WriteFixture(name);
            WriteFixture("REVIEWED.gguf");
        }
        else
        {
            string target = Path.Combine(_root, "outside.gguf");
            File.WriteAllText(target, "fixture");
            File.CreateSymbolicLink(path, target);
        }
        var file = new FileInfo(path);
        Assert.Throws<ReviewedLocalChatModelChangedException>(() => ChatRoutingPreferenceStore.SetReviewedLocalModel(
            new(name, file.Length, file.LastWriteTimeUtc), _root, _models));
        Assert.Equal("parux-manual:incumbent.gguf", ChatRoutingPreferenceStore.GetDto(_root).Selector);
    }

    [Fact]
    public void Discover_uses_only_the_intent_bound_desktop_owner_action()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string server = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.Server", "MobileControlEndpoints.cs"));
        const string endpoint = "/api/v1/chat/model-routing/reviewed-intent";
        int reviewed = server.IndexOf("app.MapPost(\"" + endpoint + "\"", StringComparison.Ordinal);
        Assert.True(reviewed >= 0);
        string route = server[reviewed..server.IndexOf("app.MapGet(\"/api/v1/chat/model-routing/tuning\"", reviewed, StringComparison.Ordinal)];
        Assert.Contains("}).RequireDesktopOwner();", route, StringComparison.Ordinal);
        Assert.Contains("ApplyReviewedSelectionIntent(request, ct: ct)", route, StringComparison.Ordinal);

        Assert.False(WebSessionEndpointPolicy.IsAllowed("POST", new Microsoft.AspNetCore.Http.PathString(endpoint)));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("POST", endpoint));
        string fixture = File.ReadAllText(Path.Combine(root.FullName, "tests", "PaRuX.Server.Tests", "Fixtures",
            "web-session-route-decisions.txt"));
        Assert.Contains("DENY POST " + endpoint, fixture.Split('\n').Select(line => line.TrimEnd('\r')));

        string appRoot = Path.Combine(root.FullName, "src", "PaRuX.App");
        string client = File.ReadAllText(Path.Combine(appRoot, "Services", "ModelRoutingClient.cs"));
        Assert.Contains("new ReviewedChatSelectionRequest(reviewed.FileName, reviewed.SizeBytes, reviewed.LastWriteTimeUtc, intent)", client, StringComparison.Ordinal);
        string discover = File.ReadAllText(Path.Combine(appRoot, "Views", "ModelHubView.Discover.cs"));
        string use = discover[discover.IndexOf("private async Task DiscoverUseAsync", StringComparison.Ordinal)
            ..discover.IndexOf("private static string AudioCapabilityOf", StringComparison.Ordinal)];
        int read = use.IndexOf("ReadReviewedSelectionIntentAsync(reviewedPeer, lifetime.Token)", StringComparison.Ordinal);
        int consent = use.IndexOf("await confirm.ShowAsync()", StringComparison.Ordinal);
        int commit = use.IndexOf("UseReviewedLocalModelWithIntentAsync(", StringComparison.Ordinal);
        Assert.True(read >= 0 && read < consent && consent < commit);
        Assert.DoesNotContain("UseReviewedLocalModelAsync", use, StringComparison.Ordinal);
        Assert.DoesNotContain("SetChatPreferenceAsync", use, StringComparison.Ordinal);
        Assert.Contains("if (!OwnsReview() || lifetime.IsCancellationRequested)", use, StringComparison.Ordinal);
    }

    [Fact]
    public void Discover_reviewed_use_requires_the_original_attested_inventory_and_exact_visible_entry()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string app = Path.Combine(root.FullName, "src", "PaRuX.App");
        string routing = File.ReadAllText(Path.Combine(app, "Services", "ModelRoutingClient.cs"));
        int readStart = routing.IndexOf("ReadManagedInventoryForReviewAsync(", StringComparison.Ordinal);
        int useStart = routing.IndexOf("private const string ReviewedSelectionIntentRoute", StringComparison.Ordinal);
        Assert.True(readStart >= 0 && useStart > readStart);
        string reader = routing[readStart..useStart];
        Assert.Contains("SendReviewedAsync<List<ManagedModelInfo>>", reader, StringComparison.Ordinal);
        Assert.Contains("TryReadReviewedCoreIdentity() == peer ? peer : null", reader, StringComparison.Ordinal);
        Assert.Contains("ListManagedModelsAsync(ct).ConfigureAwait(false), null", reader, StringComparison.Ordinal);
        string action = routing[useStart..routing.IndexOf("public Task<AutoRoutingTuningDto>", useStart, StringComparison.Ordinal)];
        Assert.Contains("TryReadReviewedCoreIdentity() != peer", action, StringComparison.Ordinal);
        Assert.Contains("SendReviewedAsync<ReviewedChatSelectionReceipt>", action, StringComparison.Ordinal);
        Assert.Contains("return current == receipt.Intent ? receipt.Preference", action, StringComparison.Ordinal);
        Assert.DoesNotContain("reviewed-local", action, StringComparison.Ordinal);
        Assert.DoesNotContain("EnsureRunningAsync", action, StringComparison.Ordinal);
        Assert.DoesNotContain("RestartAsync", action, StringComparison.Ordinal);
        Assert.DoesNotContain("SetChatPreferenceAsync", action, StringComparison.Ordinal);

        string transport = File.ReadAllText(Path.Combine(app, "Services", "MediaCheckpointsClient.cs"));
        int typedStart = transport.IndexOf("internal static async Task<T> SendReviewedAsync", StringComparison.Ordinal);
        Assert.True(typedStart >= 0);
        string typedSend = transport[typedStart..transport.IndexOf("private static async Task<T> SendAsync", typedStart, StringComparison.Ordinal)];
        Assert.Contains("new ExpectedPeerIdentity(identity.ProcessId, identity.ProcessStartUtcTicks, identity.ImagePath)", typedSend, StringComparison.Ordinal);
        Assert.Contains("allowUnattestedWhenPlatformUnsupported: false", typedSend, StringComparison.Ordinal);
        string hub = File.ReadAllText(Path.Combine(app, "Views", "ModelHubView.cs"));
        Assert.Contains("_discoverReviewedInventory = reviewedInventory.Peer is { } peer ? (_managedModels, peer) : null;", hub, StringComparison.Ordinal);
        string discover = File.ReadAllText(Path.Combine(app, "Views", "ModelHubView.Discover.cs"));
        Assert.Contains("ReferenceEquals(reviewed.Models, _managedModels)", discover, StringComparison.Ordinal);
        Assert.Contains("_discoverReviewedPeers.Add(discoverEntry, reviewed.Peer)", discover, StringComparison.Ordinal);
        Assert.Contains("_discoverEntries.Any(visible => ReferenceEquals(visible, entry))", discover, StringComparison.Ordinal);
        Assert.Contains("reviewed, reviewedPeer, intent, lifetime.Token", discover, StringComparison.Ordinal);
        Assert.Contains("PaRuXServerController.TryReadReviewedCoreIdentity() == reviewedPeer", discover, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(currentFile, file)", discover, StringComparison.Ordinal);
    }

    private FileInfo WriteFixture(string name)
    {
        string path = Path.Combine(_models, name);
        File.WriteAllText(path, "fixture");
        return new FileInfo(path);
    }

    private void SaveIncumbent()
    {
        WriteFixture("incumbent.gguf");
        ChatRoutingPreferenceStore.Set(new SetChatRoutingPreferenceRequest
        {
            Mode = RouteMode.Manual, ManualModelFileName = "incumbent.gguf"
        }, _root, _models);
    }

}
