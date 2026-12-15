using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateLocalImportEvidenceTests
{
    private const string Name = "selected-fixture.gguf";
    private const long Bytes = 100_000;
    private static readonly string Root = Path.Combine(Path.GetPathRoot(AppContext.BaseDirectory)!, "fixture", "managed-models");
    private static readonly string ExactPath = Path.Combine(Root, Name);

    [Fact]
    public void The_import_acknowledgement_is_bound_to_the_reviewed_name_size_and_managed_path()
    {
        var match = Assert.IsType<CorporateLocalImportEvidence.ImportedFile>(
            CorporateLocalImportEvidence.MatchImport(Name, Bytes, Root, Import()));
        Assert.Equal(Name, match.FileName);
        Assert.Equal(ExactPath, match.ManagedPath);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("renamed")]
    [InlineData("resized")]
    [InlineData("foreign-library")]
    [InlineData("relative-location")]
    [InlineData("unresolved-path")]
    [InlineData("ambiguous-split")]
    [InlineData("unknown-root")]
    [InlineData("invalid-root")]
    public void A_different_or_unproven_import_never_supplies_a_path_for_role_change(string scenario)
    {
        ManagedModelInfo? reply = Import();
        string? directory = Root;
        switch (scenario)
        {
            case "missing": reply = null; break;
            case "renamed": reply.FileName = "another-fixture.gguf"; break;
            case "resized": reply.SizeBytes++; break;
            case "foreign-library": reply.FilePath = Path.Combine(Path.GetDirectoryName(Root)!, Name); break;
            case "relative-location": reply.FilePath = Name; break;
            case "unresolved-path": reply.FilePath = Path.Combine(Root, "nested", "..", Name); break;
            case "ambiguous-split": reply.SplitSet = new ManagedModelSplitInfo { Complete = false }; break;
            case "unknown-root": directory = null; break;
            case "invalid-root": directory = Root + "\0"; break;
            default: throw new ArgumentOutOfRangeException(nameof(scenario));
        }
        Assert.Null(CorporateLocalImportEvidence.MatchImport(Name, Bytes, directory, reply));
    }

    [Theory]
    [InlineData("wrong-role")]
    [InlineData("wrong-kind")]
    [InlineData("fallback")]
    [InlineData("missing-file")]
    [InlineData("automatic")]
    [InlineData("legacy-origin")]
    [InlineData("contradictory-origin")]
    [InlineData("different-path")]
    [InlineData("missing")]
    public void A_role_response_must_confirm_the_exact_configured_standard_chat_selection(string scenario)
    {
        ModelRoleStatus? role = Role();
        switch (scenario)
        {
            case "wrong-role": role.Role = "fast"; break;
            case "wrong-kind": role.Kind = "media"; break;
            case "fallback": role.IsSubstituted = true; break;
            case "missing-file": role.FileExists = false; break;
            case "automatic": role.OverrideOrigin = "auto-assigned"; break;
            case "legacy-origin": role.OverrideOrigin = "unknown-legacy"; break;
            case "contradictory-origin": role.IsOverridden = false; break;
            case "different-path": role.ModelPath = Path.Combine(Root, "other-fixture.gguf"); break;
            case "missing": role = null; break;
            default: throw new ArgumentOutOfRangeException(nameof(scenario));
        }
        Assert.Equal(CorporateLocalImportEvidence.ChatAssignment.Unconfirmed,
            CorporateLocalImportEvidence.CheckChatAssignment(Accepted(), role));
    }

    [Theory]
    [InlineData(false, "Core reports it as the Chat default", "Model loading was not verified", "Chat assignment is unconfirmed")]
    [InlineData(true, "Core lo indica come predefinito per la Chat", "Il caricamento non è stato verificato", "assegnazione alla Chat non confermata")]
    public void Honest_confirmation_distinguishes_a_user_override_from_the_exact_default_and_from_loading(
        bool italian, string fallback, string notLoaded, string unconfirmed)
    {
        var receipt = Accepted();
        ModelRoleStatus reply = Role();
        var overridden = CorporateLocalImportEvidence.CheckChatAssignment(receipt, reply);
        Assert.Equal(CorporateLocalImportEvidence.ChatAssignment.Explicit, overridden);
        reply.IsOverridden = false;
        reply.OverrideOrigin = null;
        var currentDefault = CorporateLocalImportEvidence.CheckChatAssignment(receipt, reply);
        Assert.Equal(CorporateLocalImportEvidence.ChatAssignment.MatchesDefault, currentDefault);

        string explicitText = CorporateLocalImportEvidence.DescribeAssignment(receipt, overridden, italian);
        string defaultText = CorporateLocalImportEvidence.DescribeAssignment(receipt, currentDefault, italian);
        string unknown = CorporateLocalImportEvidence.DescribeAssignment(receipt, CorporateLocalImportEvidence.ChatAssignment.Unconfirmed, italian);
        Assert.Contains(fallback, defaultText);
        Assert.DoesNotContain(fallback, explicitText);
        Assert.Contains(notLoaded, explicitText);
        Assert.Contains(notLoaded, defaultText);
        Assert.Contains(unconfirmed, unknown);
        Assert.DoesNotContain(ExactPath, explicitText + defaultText + unknown);
    }

    [Fact]
    public void The_corporate_picker_only_requests_assignment_after_import_confirmation()
    {
        string? path = null;
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", "ModelHubView.Corporate.cs");
            if (File.Exists(candidate)) { path = candidate; break; }
        }
        string source = File.ReadAllText(Assert.IsType<string>(path));
        int begin = source.IndexOf("private async Task ImportCorporateGgufAsync(", StringComparison.Ordinal);
        int import = source.IndexOf("await ModelDownloadClient.Current.ImportManagedModelAsync", begin, StringComparison.Ordinal);
        int gate = source.IndexOf("CorporateLocalImportEvidence.MatchImport(", import, StringComparison.Ordinal);
        int assign = source.IndexOf("await ModelRolesClient.Current.SetRoleAsync(", gate, StringComparison.Ordinal);
        int readback = source.IndexOf("CorporateLocalImportEvidence.CheckChatAssignment(exact, confirmed)", assign, StringComparison.Ordinal);
        Assert.True(begin >= 0 && begin < import && import < gate && gate < assign && assign < readback);
        Assert.Contains("return;", source[gate..assign]);
        Assert.Contains("if (action == ContentDialogResult.Primary)", source[gate..assign]);
        Assert.Contains("SetRoleAsync(\"standard\", exact.ManagedPath", source[assign..readback]);
    }

    [Fact]
    public void The_source_observation_detects_a_same_size_write_time_change_and_rejects_non_gguf()
    {
        string directory = Path.Combine(Path.GetTempPath(), "px-corporate-import-observation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, Name);
            var contents = new byte[Bytes];
            "GGUF"u8.CopyTo(contents);
            File.WriteAllBytes(path, contents);
            var before = Assert.IsType<CorporateLocalImportEvidence.SourceObservation>(CorporateLocalImportEvidence.ObserveSource(path));
            Assert.Equal(before, CorporateLocalImportEvidence.ObserveSource(path));
            File.SetLastWriteTimeUtc(path, before.WriteUtc.AddMinutes(2));
            Assert.NotEqual(before, CorporateLocalImportEvidence.ObserveSource(path));
            Assert.Equal(Bytes, new FileInfo(path).Length);
            contents[0] = 0;
            File.WriteAllBytes(path, contents);
            Assert.Null(CorporateLocalImportEvidence.ObserveSource(path));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void Leaving_the_hub_or_changing_tabs_retires_the_import_before_late_assignment()
    {
        string Read(string leaf)
        {
            string relative = Path.Combine("src", "PaRuX.App", "Views", leaf);
            DirectoryInfo? root = new(AppContext.BaseDirectory);
            while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
            Assert.NotNull(root);
            return File.ReadAllText(Path.Combine(root.FullName, relative));
        }

        Assert.Contains("RetireCorporateImportReview();", Read("ModelHubView.cs"));
        Assert.Contains("RetireCorporateImportReview();", Read("ModelHubView.Tabs.cs"));
        string actions = Read("ModelHubView.Corporate.cs");
        int confirm = actions.IndexOf("await confirm.ShowAsync()", StringComparison.Ordinal);
        int import = actions.IndexOf("await ModelDownloadClient.Current.ImportManagedModelAsync", confirm, StringComparison.Ordinal);
        int assignment = actions.IndexOf("await ModelRolesClient.Current.SetRoleAsync", import, StringComparison.Ordinal);
        Assert.True(confirm >= 0 && confirm < import && import < assignment);
        Assert.Contains("ObserveSource(reviewed.FullPath) != reviewed", actions[confirm..import]);
        Assert.Contains("if (!IsCurrent()) return;", actions[import..assignment]);
    }

    [Theory]
    [InlineData(DriveType.Fixed, true)]
    [InlineData(DriveType.Removable, true)]
    [InlineData(DriveType.Ram, true)]
    [InlineData(DriveType.Network, false)]
    [InlineData(DriveType.NoRootDirectory, false)]
    [InlineData(DriveType.Unknown, false)]
    public void The_offline_source_gate_does_not_inspect_paths_on_unconfirmed_or_network_volumes(DriveType type, bool allowed)
    {
        int inspections = 0;
        Assert.Equal(allowed, CorporateModelImportPolicy.IsMaterializedLocalSource(ExactPath, path =>
        {
            inspections++;
            return path == ExactPath ? FileAttributes.Normal : FileAttributes.Directory;
        }, _ => type));
        Assert.Equal(allowed, inspections > 0);
    }

    [Theory]
    [InlineData(FileAttributes.Offline)]
    [InlineData(FileAttributes.Device)]
    [InlineData(FileAttributes.ReparsePoint)]
    [InlineData((FileAttributes)0x00040000)]
    [InlineData((FileAttributes)0x00400000)]
    public void The_offline_source_gate_refuses_a_deferred_or_redirected_leaf_or_ancestor(FileAttributes unsuitable)
    {
        Assert.False(CorporateModelImportPolicy.IsMaterializedLocalSource(ExactPath,
            path => path == ExactPath ? unsuitable : FileAttributes.Directory, _ => DriveType.Fixed));
        Assert.False(CorporateModelImportPolicy.IsMaterializedLocalSource(ExactPath, path =>
            path == ExactPath ? throw new InvalidOperationException("The refused ancestor must not be traversed.")
                : path == Root ? unsuitable | FileAttributes.Directory : FileAttributes.Directory, _ => DriveType.Fixed));
    }

    [Theory]
    [InlineData(@"\\server\share\fixture.gguf")]
    [InlineData("//server/share/fixture.gguf")]
    [InlineData(@"\\?\UNC\server\share\fixture.gguf")]
    [InlineData("relative.gguf")]
    public void The_offline_source_gate_refuses_ambiguous_path_syntax_before_querying_the_volume(string path) =>
        Assert.False(CorporateModelImportPolicy.IsMaterializedLocalSource(path,
            _ => throw new InvalidOperationException("Do not inspect path."),
            _ => throw new InvalidOperationException("Do not inspect volume.")));

    [Fact]
    public void The_picker_and_core_gate_local_sources_before_content_reads()
    {
        static string Read(string path)
        {
            DirectoryInfo? root = new(AppContext.BaseDirectory);
            while (root != null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
            Assert.NotNull(root);
            return File.ReadAllText(Path.Combine(root.FullName, path));
        }

        string picker = Read("src/PaRuX.App/Services/CorporateLocalImportEvidence.cs");
        int header = picker.IndexOf("CorporateModelImportPolicy.HasGgufHeader", StringComparison.Ordinal);
        Assert.True(header > 0);
        Assert.Contains("IsMaterializedLocalSource(observed.FullPath)", picker[..header]);

        string source = Read("src/PaRuX.Server/ModelDownloadService.cs");
        int begin = source.IndexOf("public ManagedModelInfo ImportManagedModel", StringComparison.Ordinal);
        int end = source.IndexOf("public async Task<ModelRepoDetails>", begin, StringComparison.Ordinal);
        string importer = source[begin..end];
        int firstGate = importer.IndexOf("corporate && !CorporateModelImportPolicy.IsMaterializedLocalSource", StringComparison.Ordinal);
        int metadata = importer.IndexOf("File.Exists(sourcePath)", StringComparison.Ordinal);
        int beforeHeader = importer.IndexOf("IsMaterializedLocalSource", metadata, StringComparison.Ordinal);
        int coreHeader = importer.IndexOf("HasGgufHeader", StringComparison.Ordinal);
        int beforeCopy = importer.IndexOf("corporate && !CorporateModelImportPolicy.IsMaterializedLocalSource", coreHeader, StringComparison.Ordinal);
        int copy = importer.IndexOf("new FileStream(sourcePath", StringComparison.Ordinal);
        Assert.True(firstGate >= 0 && firstGate < metadata && metadata < beforeHeader &&
            beforeHeader < coreHeader && coreHeader < beforeCopy && beforeCopy < copy);
    }

    [Theory]
    [InlineData("", "selected-fixture.gguf")]
    [InlineData("2", "local-copy-2-selected-fixture.gguf")]
    [InlineData("999", "local-copy-999-selected-fixture.gguf")]
    [InlineData("1", null)]
    [InlineData("0", null)]
    [InlineData("02", null)]
    [InlineData("1000", null)]
    [InlineData(" 2", null)]
    [InlineData("2 ", null)]
    [InlineData("٢", null)]
    [InlineData("2/3", null)]
    public void A_copy_number_deterministically_names_a_separate_destination(string number, string? expected)
    {
        Assert.Equal(expected, CorporateLocalImportEvidence.ChooseLibraryName(
            new(ExactPath, Name, Bytes, DateTime.UtcNow), number));
    }

    [Theory]
    [InlineData("sibling-00001-of-00002.gguf")]
    [InlineData("base-MTP.gguf")]
    [InlineData("Qwen3.5-4B-Q4_K_M.gguf")]
    [InlineData("Qwen3.5-4B-Uncensored-Q4_K_M.gguf")]
    [InlineData("base:mmproj.gguf")]
    public void Copy_naming_cannot_disguise_split_auxiliary_or_reserved_model_names(string original)
    {
        var observed = new CorporateLocalImportEvidence.SourceObservation(Path.Combine(Root, original), original, Bytes, DateTime.UtcNow);
        Assert.Null(CorporateLocalImportEvidence.ChooseLibraryName(observed, "2"));
    }

    [Fact]
    public void Separate_copy_preserves_case_quantization_and_lane_marker()
    {
        const string original = "Test-Uncensored-Q4_K_M.GGUF";
        var observed = new CorporateLocalImportEvidence.SourceObservation(Path.Combine(Root, original), original, Bytes, DateTime.UtcNow);
        Assert.Equal("local-copy-2-" + original, CorporateLocalImportEvidence.ChooseLibraryName(observed, "2"));
        var tooLong = observed with { FileName = new string('a', 235) + ".gguf" };
        Assert.Null(CorporateLocalImportEvidence.ChooseLibraryName(tooLong, "2"));
    }

    [Fact]
    public void A_separate_copy_never_assigns_the_original_existing_path()
    {
        var observed = new CorporateLocalImportEvidence.SourceObservation(ExactPath, Name, Bytes, DateTime.UtcNow);
        string copy = Assert.IsType<string>(CorporateLocalImportEvidence.ChooseLibraryName(observed, "2"));
        Assert.Null(CorporateLocalImportEvidence.MatchImport(copy, Bytes, Root, Import()));
        var reply = Import();
        reply.FilePath = Path.Combine(Root, copy);
        reply.FileName = copy;
        var imported = Assert.IsType<CorporateLocalImportEvidence.ImportedFile>(
            CorporateLocalImportEvidence.MatchImport(copy, Bytes, Root, reply));
        Assert.Equal(CorporateLocalImportEvidence.ChatAssignment.Unconfirmed,
            CorporateLocalImportEvidence.CheckChatAssignment(imported, Role()));
    }

    [Fact]
    public void The_picker_copies_only_the_previewed_explicit_number_and_never_requests_an_overwrite()
    {
        static string Read(string relative)
        {
            DirectoryInfo? root = new(AppContext.BaseDirectory);
            while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
            Assert.NotNull(root);
            return File.ReadAllText(Path.Combine(root.FullName, relative));
        }
        string ui = Read("src/PaRuX.App/Views/ModelHubView.Corporate.cs");
        Assert.Contains("ChooseLibraryName(reviewed, copy.Text)", ui);
        Assert.Contains("acceptedLibraryName = reviewedLibraryName", ui);
        Assert.Contains("SourcePath = reviewed.FullPath, FileName = exactLibraryName", ui);
        Assert.Contains("MatchImport(exactLibraryName, selectedBytes, managedDirectory, imported)", ui);
        string core = Read("src/PaRuX.Server/ModelDownloadService.cs");
        Assert.Contains("File.Move(staging, destination);", core);
        Assert.DoesNotContain("File.Move(staging, destination, overwrite: true)", core);
    }

    private static ManagedModelInfo Import() => new() { FileName = Name, SizeBytes = Bytes, FilePath = ExactPath };
    private static CorporateLocalImportEvidence.ImportedFile Accepted() => new(Name, ExactPath);
    private static ModelRoleStatus Role() => new()
    {
        Role = "standard", Kind = "text", ModelPath = ExactPath, FileExists = true,
        IsOverridden = true, OverrideOrigin = "user"
    };
}
