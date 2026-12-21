using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using System.Text;
using PaRuX.Contracts;
using PaRuX.Server.DesktopIntegration;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OfficeConnectedPresentationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-held-deck-");
    private readonly DateTimeOffset _stamp = new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_connected_deck_reads_only_held_visible_slide_bodies_at_their_authored_ordinals()
    {
        string path = Path.Combine(_root.FullName, "Exact.PPTX");
        // The visible path is not a suitable fallback; the synthetic held stream is the only admitted source.
        File.WriteAllText(path, "UNADMITTED_PATH_BYTES");
        byte[] admitted = Deck();
        var result = Assert.Single(OfficeDocumentReader.Read("office-documents", _root.FullName,
            DesktopReadLimits.Default, heldRead: (root, leaf, _, _, project) =>
            {
                Assert.Equal(_root.FullName, root);
                Assert.Equal(path, leaf);
                using var held = new MemoryStream(admitted, writable: false);
                var projected = project(held, _stamp);
                Assert.True(held.CanRead);
                return projected;
            }));

        Assert.Equal("[Slide 1]\nFIRST_VISIBLE\n[Slide 3]\nTHIRD_VISIBLE", result.Body);
        Assert.Equal("PowerPoint presentation", result.Subtitle);
        Assert.Equal(_stamp, result.Timestamp);
        Assert.Equal(path, result.Location);
        Assert.DoesNotContain("HIDDEN_BODY", result.Body);
        Assert.DoesNotContain("HIDDEN_SHAPE", result.Body);
        Assert.DoesNotContain("NOTES_BODY", result.Body);
        Assert.DoesNotContain("UNLISTED_BODY", result.Body);
        Assert.DoesNotContain("UNADMITTED_PATH_BYTES", result.Body);
        Assert.DoesNotContain("slide8.xml", result.Body);
    }

    [Theory]
    [InlineData("macro-content")]
    [InlineData("macro-part")]
    [InlineData("macro-relationship")]
    [InlineData("missing-type")]
    [InlineData("duplicate-ordinal")]
    [InlineData("duplicate-package-part")]
    [InlineData("ambiguous-shapetree")]
    [InlineData("external-slide")]
    [InlineData("invalid-xml")]
    [InlineData("text-budget")]
    [InlineData("slide-budget")]
    public void Invalid_ambiguous_macro_external_and_budget_decks_have_no_legacy_preview(string problem)
    {
        byte[] expected = Deck(problem);
        string path = Path.Combine(_root.FullName, "Preview.pptx");
        // Keep a valid ordinary deck under the leaf to catch a fallback from the refused stream.
        File.WriteAllBytes(path, Deck());
        int reads = 0;
        var results = OfficeDocumentReader.Read("office-documents", _root.FullName,
            DesktopReadLimits.Default, heldRead: (_, _, _, _, project) =>
            {
                reads++;
                using var stream = new MemoryStream(expected, writable: false);
                return project(stream, _stamp);
            });
        Assert.Equal(1, reads);
        Assert.Empty(results);
    }

    [Fact]
    public void Retired_scope_or_changed_held_stamp_never_publishes_any_deck()
    {
        string folder = _root.CreateSubdirectory("authorized").FullName;
        string state = _root.CreateSubdirectory("state").FullName;
        WriteDeck(folder);
        var other = _root.CreateSubdirectory("unrelated").FullName;
        WriteDeck(other);
        byte[] expected = Deck();
        bool changedStamp = false;
        int reads = 0;
        var service = new DesktopIntegrationService(state, (root, _, maximum, token, project) =>
        {
            Assert.Equal(folder, root);
            reads++;
            int observations = 0;
            long filetime = _stamp.UtcDateTime.ToFileTimeUtc();
            using var held = new MemoryStream(expected, writable: false);
            return LocalDepthPackStorage.ReadHeldOfficeTextStream(held, maximum, token, () =>
                new(filetime, filetime, changedStamp && ++observations > 1 ? filetime + 1 : filetime, 0), project);
        });
        Assert.Empty(service.ReadAllConnected());
        Assert.Equal(0, reads);
        const string id = "office-documents";
        Guid selected = service.Connect(id, folder).SelectionRevision!.Value;
        Assert.Single(service.ReadReviewedSelection(id, selected, DesktopReadLimits.Default));
        changedStamp = true;
        Assert.Empty(service.ReadReviewedSelection(id, selected, DesktopReadLimits.Default));
        Assert.NotNull(service.SetReadsPaused(id, selected, paused: true));
        Assert.Throws<InvalidOperationException>(() => service.ReadReviewedSelection(id, selected, DesktopReadLimits.Default));
        Assert.Empty(service.ReadAllConnected());
        Assert.Equal(2, reads);

        static void WriteDeck(string root) => File.WriteAllBytes(Path.Combine(root, "preview.pptx"), Deck());
    }

    [Fact]
    public void A_same_path_grant_replacement_during_projection_cannot_publish_the_old_view()
    {
        const string id = "office-documents";
        string folder = _root.CreateSubdirectory("reviewed").FullName;
        string state = _root.CreateSubdirectory("state").FullName;
        File.WriteAllBytes(Path.Combine(folder, "preview.pptx"), Deck());
        DesktopIntegrationService? service = null;
        Guid? changed = null;
        service = new DesktopIntegrationService(state, (root, path, _, _, project) =>
        {
            Assert.Equal(folder, root);
            using var stream = File.OpenRead(path);
            var prior = project(stream, _stamp);
            if (changed is null) changed = service!.Connect(id, folder).SelectionRevision;
            return prior;
        });
        Guid original = service.Connect(id, folder).SelectionRevision!.Value;
        Assert.Throws<InvalidOperationException>(() => service.ReadReviewedSelection(id, original, DesktopReadLimits.Default));
        Assert.NotNull(changed);
        Assert.NotEqual(original, changed!.Value);
        Assert.Single(service.ReadReviewedSelection(id, changed.Value, DesktopReadLimits.Default));
    }

    [Fact]
    public async Task Owner_preview_and_search_budgets_never_cut_a_slide_or_show_hidden_text()
    {
        const string id = "office-documents";
        string source = _root.CreateSubdirectory("reviewed").FullName;
        string persisted = _root.CreateSubdirectory("state").FullName;
        string pdf = Path.Combine(source, "Budget.pptx");
        File.WriteAllBytes(pdf, Deck("excerpt-budget"));
        var service = new DesktopIntegrationService(persisted, (root, path, _, _, project) =>
        {
            Assert.Equal(source, root);
            using var stream = File.OpenRead(path);
            return project(stream, _stamp);
        });
        Guid revision = service.Connect(id, source).SelectionRevision!.Value;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(service);
        await using var app = builder.Build();
        AppConnectorDiscoveryEndpoints.MapAppConnectorDiscovery(app);
        RouteEndpoint ownerRoute = Assert.Single(((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints)
            .OfType<RouteEndpoint>(), e => e.RoutePattern.RawText == LocalSourcePreviewReceipt.Route);
        var context = new DefaultHttpContext { RequestServices = app.Services };
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Items["PaRuXOwner"] = "desktop";
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = LocalSourcePreviewReceipt.Route.Replace("{id}", id, StringComparison.Ordinal);
        context.Request.RouteValues["id"] = id;
        context.Request.QueryString = new QueryString($"?revision={revision:D}&limit=1");
        await ownerRoute.RequestDelegate!(context);
        Assert.Equal(200, context.Response.StatusCode);
        var result = JsonSerializer.Deserialize<LocalSourcePreviewReceipt>(buffer.ToArray(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("[Slide 3]\nTHIRD_VISIBLE", Assert.Single(result!.Items).Excerpt);

        var tool = new DesktopIntegrationTools(service);
        string unavailable = await tool.CallAsync(DesktopIntegrationTools.SearchToolName,
            JsonSerializer.Serialize(new { query = "LONG_MARKER", kind = "documents" }), default);
        Assert.Contains("No complete matching slide fits", unavailable);
        Assert.DoesNotContain("LONG_MARKER", unavailable);
        string shortHit = await tool.CallAsync(DesktopIntegrationTools.SearchToolName,
            JsonSerializer.Serialize(new { query = "THIRD_VISIBLE", kind = "documents" }), default);
        Assert.Contains("[Slide 3]\nTHIRD_VISIBLE", shortHit);
        Assert.DoesNotContain("HIDDEN_BODY", shortHit);
        string full = await tool.CallAsync(DesktopIntegrationTools.ReadToolName, JsonSerializer.Serialize(new { location = pdf }), default);
        Assert.Contains("[Slide 1]\nLONG_MARKER", full);
        Assert.Contains("END_OF_VISIBLE", full);
        Assert.Contains("[Slide 3]\nTHIRD_VISIBLE", full);
    }

    [Fact]
    public void Ordinary_Word_keeps_the_legacy_reader_and_excerpt()
    {
        string word = Path.Combine(_root.FullName, "Normal.docx");
        using (var doc = WordprocessingDocument.Create(word, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
            doc.AddMainDocumentPart().Document = new Document(new Body(new Paragraph(new Run(new Text("Synthetic unchanged Word body")))));
        DesktopItem result = Assert.Single(OfficeDocumentReader.Read("office-documents", _root.FullName,
            DesktopReadLimits.Default, heldRead: (_, _, _, _, _) => throw new InvalidOperationException("Word must keep its existing path.")));
        Assert.Equal("Synthetic unchanged Word body", result.Body);
        Assert.Equal("Word document", result.Subtitle);
        Assert.Null(result.WholeSlideExcerpt(400));
    }

    [Fact]
    public void Existing_archive_projection_keeps_package_part_citations_and_does_not_inherit_connector_type_rules()
    {
        using var stream = new MemoryStream(Deck("missing-type"));
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.True(ArchivePresentationTextReader.Read(stream, sink, 1_000_000));
        var parsed = sink.Build("fixture.pptx", "archive");
        Assert.Equal(new[] { "FIRST_VISIBLE", "THIRD_VISIBLE" }, parsed.Segments.Select(row => row.Text));
        Assert.Equal(new[] { "ppt/slides/slide8.xml", "ppt/slides/slide2.xml" }, parsed.Segments.Select(row => row.Position.Heading));
        Assert.All(parsed.Segments, row => Assert.Null(row.Position.Slide));
    }

    [Theory]
    [InlineData(@"C:\Approved", @"C:\Approved\Reviewed\Slides.PPTX", true)]
    [InlineData(@"C:\Approved", @"C:\Different\Slides.pptx", false)]
    [InlineData(@"C:\Approved", @"C:\Approved\Slides.pptm", false)]
    [InlineData(@"C:\Approved", @"C:\Approved\Slides.pptx:alternate", false)]
    [InlineData(@"C:\Approved", @"C:\Approved\NUL.pptx", false)]
    [InlineData(@"\\host\share", @"\\host\share\Slides.pptx", false)]
    public void Powerpoint_path_must_be_an_ordinary_exact_local_descendant(string root, string path, bool admitted) =>
        Assert.Equal(admitted, LocalDepthPackStorage.IsExactOfficeTextDocumentPath(root, path));

    private static byte[] Deck(string? problem = null)
    {
        const string p = "http://schemas.openxmlformats.org/presentationml/2006/main";
        const string a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        const string r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string package = "http://schemas.openxmlformats.org/package/2006/relationships";
        const string types = "http://schemas.openxmlformats.org/package/2006/content-types";
        string mainType = problem == "macro-content"
            ? "application/vnd.ms-powerpoint.presentation.macroEnabled.main+xml"
            : "application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml";
        int[] order = problem == "slide-budget" ? Enumerable.Range(1, 129).ToArray() : [8, 41, 2];
        string[] live = order.Select((number, position) =>
            $"<p:sldId id=\"{(problem == "duplicate-ordinal" ? 256 : 256 + position)}\" r:id=\"rId{number}\"/>").ToArray();
        string[] relationships = order.Select(number =>
            problem == "external-slide" && number == 2
            ? $"<Relationship Id=\"rId{number}\" Type=\"{r}/slide\" Target=\"https://example.invalid/fixture.xml\" TargetMode=\"External\"/>"
            : $"<Relationship Id=\"rId{number}\" Type=\"{r}/slide\" Target=\"slides/slide{number}.xml\"/>").ToArray();
        var parts = new List<(string Path, string Xml)>
        {
            ("[Content_Types].xml", $"<Types xmlns=\"{types}\"><Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                (problem=="missing-type" ? "" : $"<Override PartName=\"/ppt/presentation.xml\" ContentType=\"{mainType}\"/>") + "</Types>"),
            ("_rels/.rels", $"<Relationships xmlns=\"{package}\"><Relationship Id=\"rId1\" Type=\"{r}/officeDocument\" Target=\"ppt/presentation.xml\"/></Relationships>"),
            ("ppt/presentation.xml", $"<p:presentation xmlns:p=\"{p}\" xmlns:r=\"{r}\"><p:sldIdLst>" + string.Concat(live) + "</p:sldIdLst></p:presentation>"),
            ("ppt/_rels/presentation.xml.rels", $"<Relationships xmlns=\"{package}\">" + string.Concat(relationships) +
                (problem == "macro-relationship" ? $"<Relationship Id=\"extra\" Type=\"{r}/vbaProject\" Target=\"unused.bin\"/>" : "") + "</Relationships>"),
            ("ppt/notesSlides/notesSlide1.xml", "NOTES_BODY"),
            ("ppt/slides/_rels/slide8.xml.rels", $"<Relationships xmlns=\"{package}\"><Relationship Id=\"rId1\" Type=\"{r}/notesSlide\" Target=\"../notesSlides/notesSlide1.xml\"/></Relationships>"),
            ("ppt/slides/slide1001.xml", DrawSlide("UNLISTED_BODY")),
        };
        foreach (int i in order)
            parts.Add(($"ppt/slides/slide{i}.xml", i == 2 && problem == "invalid-xml" ? "<corrupt" :
                DrawSlide(i switch { 8 when problem == "excerpt-budget" => "LONG_MARKER " + new string('x', 680) + " END_OF_VISIBLE", 8 => "FIRST_VISIBLE", 41 => "HIDDEN_BODY", 2 when problem == "text-budget" => new string('x', 8200), 2 => "THIRD_VISIBLE", _ => "fixture" },
                    hidden: i == 41, ambiguous: i == 2 && problem == "ambiguous-shapetree")));
        if (problem == "macro-part") parts.Add(("ppt/vbaProject.bin", "synthetic never executed"));
        if (problem == "duplicate-package-part") parts.Add(("ppt/slides/slide8.xml", DrawSlide("duplicate")));
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (path, xml) in parts)
            {
                using var stream = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                stream.Write(xml);
            }
        return buffer.ToArray();

        static string DrawSlide(string body, bool hidden = false, bool ambiguous = false) =>
            $"<p:sld xmlns:p=\"{p}\" xmlns:a=\"{a}\"{(hidden ? " show=\"0\"" : "")}><p:cSld><p:spTree>" +
            "<p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"group\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/>" +
            Shape(body, false) + Shape("HIDDEN_SHAPE", true) + "</p:spTree>" +
            (ambiguous ? "<p:spTree/>" : "") + "</p:cSld></p:sld>";

        static string Shape(string text, bool hide) => "<p:sp><p:nvSpPr><p:cNvPr id=\"2\" name=\"fixture\"" +
            (hide ? " hidden=\"1\"" : "") + "/><p:cNvSpPr/><p:nvPr/></p:nvSpPr><p:spPr/><p:txBody><a:bodyPr/><a:lstStyle/>" +
            "<a:p><a:r><a:t>" + text + "</a:t></a:r></a:p></p:txBody></p:sp>";
    }

    public void Dispose() => _root.Delete(recursive: true);
}
