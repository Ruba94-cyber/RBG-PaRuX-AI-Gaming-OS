using System.Text.Json;
using PaRuX.Server.Knowledge;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentIndexStatusEvidenceTests
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Reads_the_exact_terminal_Core_wire_shape_without_showing_source_or_document_paths()
    {
        const string privatePath = "private-directory/not-for-output.txt";
        var job = new KnowledgeJobStatus("source-a", "done",
            new IndexProgress("done", 34, 3, 5, 7, 11, 13, 17, 0, 0, privatePath),
            privatePath, DateTime.UnixEpoch);
        var status = JsonSerializer.SerializeToElement(new
        {
            job, files = 70, chunks = 80,
            problems = new[] { new IndexFileProblem(privatePath, "failed", privatePath) },
        }, Wire);

        var evidence = DocumentIndexStatusEvidence.Read(status, "source-a");
        Assert.Equal(new DocumentIndexUpdateCounts(3, 5, 7, 11, 13, 17), evidence.CompletedUpdate);
        string label = DocumentIndexStatusEvidence.CompletedLabel(11, 1, evidence, false);
        Assert.Equal("Update finished with items to check", label);
        string summary = Assert.IsType<string>(evidence.Summary(completed: true, italian: false));
        Assert.Contains("3 indexed", summary);
        Assert.Contains("5 unchanged", summary);
        Assert.Contains("7 metadata only", summary);
        Assert.Contains("11 failed", summary);
        Assert.Contains("13 skipped", summary);
        Assert.Contains("17 removed from index", summary);
        Assert.DoesNotContain("70", summary);
        Assert.DoesNotContain(privatePath, summary);
        Assert.DoesNotContain("source-a", summary);
        Assert.Null(evidence.Summary(completed: false, italian: false));
    }

    [Theory]
    [InlineData("running", "running", "source-a")]
    [InlineData("cancelled", "cancelled", "source-a")]
    [InlineData("failed", "failed", "source-a")]
    [InlineData("done", "running", "source-a")]
    [InlineData("done", "done", "source-b")]
    [InlineData("done", "done", "Source-A")]
    public void Never_treats_an_unsettled_or_different_sources_job_as_a_completed_scan(string state,
        string progressState, string source)
    {
        var job = new KnowledgeJobStatus(source, state,
            new IndexProgress(progressState, 1, 1, 0, 0, 0, 0, 0, 0, 0, "private"), null, DateTime.UnixEpoch);
        var status = JsonSerializer.SerializeToElement(new { job }, Wire);
        var evidence = DocumentIndexStatusEvidence.Read(status, "source-a");
        Assert.Null(evidence.CompletedUpdate);
        Assert.Null(evidence.Summary(completed: true, italian: false));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("-1")]
    [InlineData("1.2")]
    [InlineData("2147483648")]
    [InlineData("\"4\"")]
    public void Malformed_counters_do_not_masquerade_as_zero(string badValue)
    {
        using var document = JsonDocument.Parse(
            $$"""
            {"job":
                {"sourceId":"source-a","state":"done","progress":
                    {"state":"done","indexed":3,"unchanged":5,"metadataOnly":7,"failed":{{badValue}},"skipped":13,"removed":17}
                }
            }
            """);
        Assert.Null(DocumentIndexStatusEvidence.Read(document.RootElement, "source-a").CompletedUpdate);
    }

    [Fact]
    public void All_independently_reported_withheld_formats_remain_visible_without_a_previous_job()
    {
        using var document = JsonDocument.Parse("""
            {"job":null,
             "wordCacheGuidance":{"code":"word_rescan_required","path":"not-for-output.docx"},
             "workbookCacheGuidance":{"code":"workbook_rescan_required"},
             "presentationCacheGuidance":{"code":"presentation_rescan_required"},
             "archiveCacheGuidance":{"code":"archive_rescan_required"}}
            """);
        var evidence = DocumentIndexStatusEvidence.Read(document.RootElement, "source-a");
        Assert.Null(evidence.CompletedUpdate);
        Assert.Equal(WithheldDocumentProjections.Word | WithheldDocumentProjections.Workbook
            | WithheldDocumentProjections.Presentation | WithheldDocumentProjections.Archive, evidence.Withheld);
        Assert.Contains("Word, spreadsheets, presentations, archives", evidence.Summary(false, false));
        Assert.Contains("Word, fogli di calcolo, presentazioni, archivi", evidence.Summary(false, true));
        Assert.DoesNotContain("not-for-output.docx", evidence.Summary(false, false));
        Assert.Contains("elementi da controllare", DocumentIndexStatusEvidence.CompletedLabel(0, 0, evidence, true));
    }

    [Fact]
    public void Missing_or_unsupported_guidance_does_not_invent_an_instruction()
    {
        using var document = JsonDocument.Parse("""
            {"job":null,"wordCacheGuidance":{"code":"workbook_rescan_required"},"archiveCacheGuidance":true}
            """);
        var evidence = DocumentIndexStatusEvidence.Read(document.RootElement, "source-a");
        Assert.Equal(WithheldDocumentProjections.None, evidence.Withheld);
        Assert.Null(evidence.Summary(true, false));
        Assert.Equal("Update finished", DocumentIndexStatusEvidence.CompletedLabel(0, 0, evidence, false));
        Assert.Equal("Update finished with items to check", DocumentIndexStatusEvidence.CompletedLabel(0, 2, null, false));
    }

    [Fact]
    public void A_restarted_Core_can_show_existing_index_or_rescan_guidance_without_inventing_a_completed_job()
    {
        Assert.Equal("Not indexed yet", DocumentIndexStatusEvidence.IdleLabel(0, 0, null, false));
        Assert.Equal("Index present; last update unavailable", DocumentIndexStatusEvidence.IdleLabel(6, 9, null, false));
        Assert.Equal("Nuova indicizzazione necessaria", DocumentIndexStatusEvidence.IdleLabel(0, 0,
            new(null, WithheldDocumentProjections.Workbook), true));
    }

    [Fact]
    public void Existing_status_response_updates_and_clears_the_review_without_extra_io()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "DocumentSearchView.cs"));
        int a = view.IndexOf("private void UpdateFolderRow", StringComparison.Ordinal);
        int b = view.IndexOf("// Avoid destroying/recreating focused buttons", a, StringComparison.Ordinal);
        string presentation = view[a..b];
        Assert.Contains("Summary(st.State == \"done\", UiText.IsItalian)", presentation);
        Assert.Contains("row.UpdateEvidence.Text = evidence ?? string.Empty;", presentation);
        Assert.Contains("evidence is null ? Visibility.Collapsed : Visibility.Visible", presentation);
        Assert.DoesNotContain("await ", presentation);
        Assert.DoesNotContain("StartAsync", presentation);
        Assert.Contains("cached.Identity == DocumentSearchSourceIdentity.Capture(source)", view);

        string client = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "KnowledgeClient.cs"));
        int start = client.IndexOf("Task<KnowledgeSourceStatus> StatusAsync", StringComparison.Ordinal);
        string existing = client[start..client.IndexOf("Task<KnowledgeFullStatus> FullStatusAsync", start, StringComparison.Ordinal)];
        Assert.Single(existing.Split("SendAsync(", StringSplitOptions.None).Skip(1));
        Assert.Contains("DocumentIndexStatusEvidence.Read(e, id)", existing);
    }
}
