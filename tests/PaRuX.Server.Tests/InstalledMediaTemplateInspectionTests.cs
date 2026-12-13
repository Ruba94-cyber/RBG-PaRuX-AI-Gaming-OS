using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class InstalledMediaTemplateInspectionTests
{
    private static MediaCheckpointEffective Selected => new("image", "fixture.json", "selected.safetensors",
        true, [], null, FamilyId: "sdxl", LoaderNode: "1", LoaderClass: "CheckpointLoaderSimple", LoaderInput: "ckpt_name");

    [Fact]
    public void Digest_is_of_the_exact_template_bytes_and_never_checkpoint_bytes()
    {
        const string body = """{"prompt":{"1":{"class_type":"CheckpointLoaderSimple","inputs":{"ckpt_name":"template-default.safetensors"}}}}""";
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        var result = Assert.IsType<PaRuX.Contracts.InstalledMediaTemplateObservation>(
            InstalledMediaTemplateInspection.ReadTemplate(bytes, Selected));
        Assert.Equal("selected.safetensors", result.FileName);
        Assert.Equal(bytes.Length, result.TemplateBytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), result.TemplateSha256);
        Assert.NotEqual(result.TemplateSha256,
            InstalledMediaTemplateInspection.ReadTemplate(Encoding.UTF8.GetBytes(body + "\n"), Selected)!.TemplateSha256);
        string receipt = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("template-default", receipt);
        Assert.DoesNotContain("fixture.json", receipt);
        Assert.DoesNotContain("CheckpointSha256", receipt);
    }

    [Theory]
    [InlineData("OtherLoader", "\"template-default.safetensors\"")]
    [InlineData("CheckpointLoaderSimple", "[\"4\",0]")]
    [InlineData("CheckpointLoaderSimple", "\"../template-default.safetensors\"")]
    [InlineData("CheckpointLoaderSimple", "\"template-default.gguf\"")]
    public void Wrong_loader_linked_or_invalid_input_never_gets_a_template_observation(string loader, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes("{\"prompt\":{\"1\":{\"class_type\":\"" + loader
            + "\",\"inputs\":{\"ckpt_name\":" + value + "}}}}");
        Assert.Null(InstalledMediaTemplateInspection.ReadTemplate(bytes, Selected));
    }

    [Fact]
    public void Oversize_empty_and_duplicate_json_cannot_be_observed()
    {
        Assert.Null(InstalledMediaTemplateInspection.ReadTemplate(new byte[InstalledMediaTemplateInspection.MaximumTemplateBytes + 1], Selected));
        Assert.Null(InstalledMediaTemplateInspection.ReadTemplate(Array.Empty<byte>(), Selected));
        Assert.Throws<JsonException>(() => InstalledMediaTemplateInspection.ReadTemplate(
            """{"prompt":{},"prompt":{}}"""u8.ToArray(), Selected));
    }

    [Theory]
    [InlineData("sdxl-checkpoint-api.json", "image", "1", "CheckpointLoaderSimple", "ckpt_name")]
    [InlineData("flux2-klein-edit-api.json", "edit", "1", "UNETLoader", "unet_name")]
    public void Checked_in_image_and_edit_templates_match_their_declared_loader(string leaf, string type, string node,
        string loader, string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(Read("src/PaRuX.Server/Assets/config/" + leaf));
        var selection = Selected with { Type = type, LoaderNode = node, LoaderClass = loader, LoaderInput = input };
        Assert.NotNull(InstalledMediaTemplateInspection.ReadTemplate(bytes, selection));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Directory_attributes_are_read_root_first_and_refused_ancestors_stop_all_descendant_reads(
        bool missingAncestor, bool missingLeaf)
    {
        string root = Path.GetPathRoot(AppContext.BaseDirectory)!;
        string outer = Path.Combine(root, "fixture-root");
        string inner = Path.Combine(outer, "fixture-child");
        var visited = new List<string>();
        bool admitted = InstalledMediaTemplateInspection.HasOrdinaryDirectoryChain(inner, path =>
        {
            visited.Add(path);
            if ((path == outer && missingAncestor) || (path == inner && missingLeaf))
                throw new DirectoryNotFoundException();
            return path != outer || missingLeaf;
        }, allowMissingLeaf: true, isOrdinaryVolume: _ => true);
        Assert.Equal(missingLeaf, admitted);
        Assert.Equal(missingLeaf ? new[] { root, outer, inner } : new[] { root, outer }, visited);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("empty", false)]
    [InlineData("other-loader", false)]
    [InlineData("ambiguous", false)]
    [InlineData("case-alias", false)]
    [InlineData("budget", false)]
    public void Presence_requires_a_complete_bounded_unambiguous_listing(string scenario, bool accepted)
    {
        const string leaf = "selected.safetensors";
        string[] wanted = scenario switch
        {
            "ambiguous" => [leaf, leaf],
            "case-alias" => ["SELECTED.safetensors"],
            _ => [leaf]
        };
        int observed = 0;
        IEnumerable<string> Other()
        {
            if (scenario == "other-loader") yield return leaf;
            if (scenario == "budget")
                while (true) { observed++; yield return "unrelated"; }
        }
        var actual = InstalledMediaTemplateInspection.FindExactCheckpoint(leaf, () => wanted, Other,
            _ => scenario != "empty");
        Assert.Equal(accepted ? leaf : null, actual);
        if (scenario == "budget") Assert.Equal(InstalledMediaTemplateInspection.MaximumLoaderEntries + 1, observed);
    }

    [Fact]
    public void Cancellation_stops_before_touching_deeper_directories_or_advancing_a_listing()
    {
        string root = Path.GetPathRoot(AppContext.BaseDirectory)!;
        string folder = Path.Combine(root, "fixture-root");
        using var chainCancellation = new CancellationTokenSource();
        var visited = new List<string>();
        Assert.Throws<OperationCanceledException>(() =>
            InstalledMediaTemplateInspection.HasOrdinaryDirectoryChain(folder, path =>
            {
                visited.Add(path);
                chainCancellation.Cancel();
                return true;
            }, isOrdinaryVolume: _ => true, ct: chainCancellation.Token));
        Assert.Equal(new[] { root }, visited);

        using var listingCancellation = new CancellationTokenSource();
        const string leaf = "selected.safetensors";
        IEnumerable<string> Listed()
        {
            listingCancellation.Cancel();
            yield return leaf;
            throw new InvalidOperationException("No additional read is allowed after cancellation.");
        }
        Assert.Throws<OperationCanceledException>(() =>
            InstalledMediaTemplateInspection.FindExactCheckpoint(leaf, Listed,
                () => throw new InvalidOperationException("The alternate directory must not be read."),
                _ => throw new InvalidOperationException("File metadata must not be read."),
                listingCancellation.Token));
    }

    [Fact]
    public void Only_attested_explicit_desktop_details_request_the_owner_scoped_inspection()
    {
        string server = Read("src/PaRuX.Server/Program.cs");
        int begin = server.IndexOf("app.MapGet(\"/api/v1/media/checkpoints/template-observation\"", StringComparison.Ordinal);
        int end = server.IndexOf("app.MapPost(\"/api/v1/media/checkpoints/{type}\"", begin, StringComparison.Ordinal);
        string endpoint = server[begin..end];
        Assert.Contains("Headers.CacheControl = \"no-store\"", endpoint);
        Assert.Contains("InstalledMediaTemplateInspection.InspectAsync(type, file, ct)", endpoint);
        Assert.Contains("}).RequireDesktopOwner();", endpoint);
        string view = Read("src/PaRuX.App/Views/MediaModelRow.cs");
        int details = view.IndexOf("private async Task ShowDetailsAsync()", StringComparison.Ordinal);
        int mutation = view.IndexOf("private async Task OnModelChangedAsync()", details, StringComparison.Ordinal);
        string action = view[details..mutation];
        Assert.Contains("_detailsButton.Click += async (_, _) => await ShowDetailsAsync()", view);
        Assert.Contains("InspectInstalledTemplateAsync(type, selectedFile", action);
        Assert.Contains("if (!CorporateMode.IsActive && type is", action);
        Assert.Contains("registered workflow template for this file name", action, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not the workflow actually run", action);
        Assert.DoesNotContain("installed workflow template", action, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("_detailsEpoch == visit && _kindEpoch == kindEpoch && IsLoaded", action);
        Assert.Contains("Visibility == Visibility.Visible && XamlRoot == root", action);
        Assert.Contains("Visibility != Visibility.Visible && ReferenceEquals(_detailsRead, read)) RetireDetails();", action);
        int onOpen = action.IndexOf("dialog.Opened += async", StringComparison.Ordinal);
        int request = action.IndexOf("InspectInstalledTemplateAsync(type, selectedFile, read.Token)", StringComparison.Ordinal);
        int publish = action.IndexOf("if (OwnsDetails() && !CorporateMode.IsActive) evidenceLine.Text = evidence;", StringComparison.Ordinal);
        Assert.True(onOpen >= 0 && onOpen < request && request < publish);
        Assert.Contains("dialog.Closing += (_, _) => read.Cancel();", action);
        Assert.Contains("try { await dialog.ShowAsync(); }", action);
        Assert.Contains("Unloaded += (_, _) => RetireDetails();", view);
        Assert.Contains("_model.SelectionChanged += async (_, _) => { RetireDetails();", view);
        Assert.DoesNotContain("SetCheckpointAsync", action);
        string client = Read("src/PaRuX.App/Services/MediaCheckpointsClient.cs");
        int inspection = client.IndexOf("InspectInstalledTemplateAsync(", StringComparison.Ordinal);
        int next = client.IndexOf("public Task<MediaCheckpointStatus> SetCheckpointAsync", inspection, StringComparison.Ordinal);
        string read = client[inspection..next];
        Assert.Contains("TryReadReviewedCoreIdentity()", read);
        Assert.Contains("SendReviewedAsync<InstalledMediaTemplateObservation>", read);
        Assert.Contains("method: HttpMethod.Get", read);
        Assert.DoesNotContain("EnsureRunningAsync", read);
    }

    [Fact]
    public void Inspection_uses_only_the_initialized_root_and_remains_current_after_observing_the_template()
    {
        string roots = Read("src/PaRuX.Server/LocalAiPaths.cs");
        int begin = roots.IndexOf("internal static InitializedRoot? ReadInitializedRoot()", StringComparison.Ordinal);
        int end = roots.IndexOf("/// <summary>", begin + 1, StringComparison.Ordinal);
        string cached = roots[begin..end];
        Assert.Contains("Volatile.Read(ref _cachedRoot)", cached);
        Assert.DoesNotContain("ResolveRoot()", cached);
        Assert.Contains("Volatile.Write(ref _cachedRoot, new InitializedRoot(path))", roots);
        string inspection = Read("src/PaRuX.Server/InstalledMediaTemplateInspection.cs");
        Assert.Contains("ReferenceEquals(root, LocalAiPaths.ReadInitializedRoot())", inspection);
        Assert.Contains("&& !CorporateMode.IsActive", inspection);
        Assert.Contains("LocalAiPaths.ConfigDirUnder(root.Path)", inspection);
        Assert.DoesNotContain("MediaCheckpointResolution.TemplatePathFor(", inspection);
        Assert.Contains("return StillCurrent() ? observation : null;", inspection);
        string listing = Read("src/PaRuX.Server/MediaJobModelSelection.cs");
        begin = listing.IndexOf("FindRegisteredTemplateForInspection(", StringComparison.Ordinal);
        end = listing.IndexOf("internal static IReadOnlyList<Option> List(", begin, StringComparison.Ordinal);
        string selection = listing[begin..end];
        Assert.Contains("LocalAiPaths.ComfyModelFolderUnder(root.Path, loader.Folder)", selection);
        Assert.DoesNotContain("LocalAiPaths.Root", selection);
        Assert.DoesNotContain("MainModelFolderPath", selection);
        Assert.DoesNotContain("MediaContentLaneStore.Get()", selection);
    }

    private static string Read(string relative)
    {
        for (DirectoryInfo? path = new(Directory.GetCurrentDirectory()); path != null; path = path.Parent)
            if (File.Exists(Path.Combine(path.FullName, relative)))
                return File.ReadAllText(Path.Combine(path.FullName, relative));
        throw new FileNotFoundException(relative);
    }
}
