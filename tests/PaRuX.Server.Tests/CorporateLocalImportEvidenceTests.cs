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

    private static ManagedModelInfo Import() => new() { FileName = Name, SizeBytes = Bytes, FilePath = ExactPath };
    private static CorporateLocalImportEvidence.ImportedFile Accepted() => new(Name, ExactPath);
    private static ModelRoleStatus Role() => new()
    {
        Role = "standard", Kind = "text", ModelPath = ExactPath, FileExists = true,
        IsOverridden = true, OverrideOrigin = "user"
    };
}
