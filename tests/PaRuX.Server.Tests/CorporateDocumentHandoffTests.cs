using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateDocumentHandoffTests
{
    private const string Original = @"X:\fixture\manual.pdf";
    private const string Parent = @"X:\fixture";
    private static readonly CorporateDocumentHandoff.FileStamp Stamp = new(100, 2, 1);

    [Theory]
    [InlineData(@"\missing-root.pdf")]
    [InlineData(@"\\fixture\folder\manual.pdf")]
    [InlineData(@"X:relative.pdf")]
    [InlineData(@"X:\fixture\manual.xlsm")]
    [InlineData(@"X:\fixture\manual.url")]
    [InlineData(@"X:\fixture\manual.exe")]
    [InlineData(@"X:\fixture\NUL.pdf")]
    public void Unsupported_originals_are_refused_before_any_file_or_drive_probe(string path)
    {
        Assert.Null(CorporateDocumentHandoff.Observe(path,
            _ => throw new InvalidOperationException("Unexpected drive query."),
            _ => throw new InvalidOperationException("Unexpected metadata query."),
            _ => throw new InvalidOperationException("Unexpected identity query.")));
    }

    [Theory]
    [InlineData(DriveType.Network)]
    [InlineData(DriveType.Unknown)]
    public void An_unverified_or_remote_drive_does_not_trigger_a_path_probe(DriveType storage)
    {
        Assert.Null(CorporateDocumentHandoff.Observe(Original, _ => storage,
            _ => throw new InvalidOperationException("Unexpected metadata query."),
            _ => throw new InvalidOperationException("Unexpected identity query.")));
    }

    [Theory]
    [InlineData(FileAttributes.Directory | FileAttributes.ReparsePoint)]
    [InlineData(FileAttributes.Directory | FileAttributes.Offline)]
    [InlineData(FileAttributes.Directory | (FileAttributes)0x00440000)]
    public void An_unresolved_or_redirected_parent_never_probes_its_child(FileAttributes parent)
    {
        var seen = new List<string>();
        Assert.Null(CorporateDocumentHandoff.Observe(Original, _ => DriveType.Fixed,
            path =>
            {
                seen.Add(path);
                return path == Parent ? parent : FileAttributes.Directory;
            }, _ => throw new InvalidOperationException("Unexpected identity query.")));
        Assert.Equal(new[] { "X:\\", Parent }, seen);
    }

    [Fact]
    public void A_confirmed_candidate_changes_when_drive_or_file_metadata_changes()
    {
        var first = CorporateDocumentHandoff.Observe(Original, _ => DriveType.Fixed, Ordinary, _ => Stamp);
        Assert.NotNull(first);
        Assert.Equal(first, CorporateDocumentHandoff.Observe(Original, _ => DriveType.Fixed, Ordinary, _ => Stamp));
        Assert.NotEqual(first, CorporateDocumentHandoff.Observe(Original, _ => DriveType.Removable, Ordinary, _ => Stamp));
        Assert.NotEqual(first, CorporateDocumentHandoff.Observe(Original, _ => DriveType.Fixed, Ordinary,
            _ => Stamp with { LastWriteTicks = 3 }));
        Assert.NotEqual(first, CorporateDocumentHandoff.Observe(Original, _ => DriveType.Fixed, Ordinary,
            _ => Stamp with { CreationTicks = 7 }));
        Assert.Null(CorporateDocumentHandoff.Observe(Original, _ => DriveType.Fixed,
            path => path == Original ? FileAttributes.Offline : FileAttributes.Directory, _ => Stamp));
    }

    [Fact]
    public void A_parent_that_changes_during_observation_cannot_yield_a_review()
    {
        bool changed = false;
        Assert.Null(CorporateDocumentHandoff.Observe(Original, _ => DriveType.Fixed,
            path => changed && path == Parent ? FileAttributes.Directory | FileAttributes.ReparsePoint : Ordinary(path),
            _ =>
            {
                changed = true;
                return Stamp;
            }));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Consent_to_open_cannot_act_after_its_own_result_or_click_is_superseded(bool replaced, bool newerClick)
    {
        var view = new DocumentSearchOpenFeedback();
        var results = view.BeginResults();
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int dispatched = 0;
        var observed = new List<string>();
        Task pending = view.OpenReviewedAsync(results, async current =>
        {
            await reply.Task;
            if (!current()) return null;
            dispatched++;
            return "fixture";
        }, observed.Add);
        if (replaced) view.BeginResults();
        if (newerClick) await view.OpenAsync(results, () => Task.FromResult("newer"), observed.Add);
        reply.SetResult();
        await pending;
        Assert.Equal(replaced || newerClick ? 0 : 1, dispatched);
        Assert.Equal(newerClick ? new[] { "newer" } : replaced ? Array.Empty<string>() : new[] { "fixture" }, observed);
    }

    [Fact]
    public void The_production_corporate_handoff_is_reviewed_and_does_not_use_the_positioning_launcher()
    {
        string view = File.ReadAllText(Source("src/PaRuX.App/Views/DocumentSearchView.cs"));
        int review = view.IndexOf("DocumentOpener.ReviewCorporateOriginal(path)", StringComparison.Ordinal);
        int consent = view.IndexOf("await dialog.ShowAsync()", review, StringComparison.Ordinal);
        int open = view.IndexOf("DocumentOpener.OpenReviewedCorporateOriginal(", consent, StringComparison.Ordinal);
        Assert.True(review >= 0 && review < consent && consent < open);
        Assert.Contains("|| !isCurrent()) return null;", view[consent..open]);
        Assert.Contains("PaRuX cannot guarantee the external app stays offline.", view[review..open]);

        string opener = File.ReadAllText(Source("src/PaRuX.App/Services/DocumentOpener.cs"));
        int guard = opener.IndexOf("if (CorporateMode.IsActive)", StringComparison.Ordinal);
        int probe = opener.IndexOf("File.Exists(path)", StringComparison.Ordinal);
        Assert.True(guard >= 0 && guard < probe);
        int begin = opener.IndexOf("internal static string OpenReviewedCorporateOriginal(", StringComparison.Ordinal);
        int shell = opener.IndexOf("Process.Start(", begin, StringComparison.Ordinal);
        int end = opener.IndexOf("private static async Task<int> RunScriptAsync", shell, StringComparison.Ordinal);
        Assert.Contains("ReviewCorporateOriginal(approved.Path) != approved", opener[begin..shell]);
        Assert.DoesNotContain("RunScriptAsync(", opener[begin..end]);
        Assert.DoesNotContain("msedge.exe", opener[begin..end]);
    }

    private static string Source(string relative)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, relative);
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException(relative);
    }

    private static FileAttributes Ordinary(string path) => path == Original ? FileAttributes.Normal : FileAttributes.Directory;
}
