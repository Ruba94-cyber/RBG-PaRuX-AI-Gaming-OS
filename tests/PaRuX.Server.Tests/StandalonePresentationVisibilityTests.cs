using System.IO.Compression;
using System.Text;
using PaRuX.Documents;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using PaRuX.Server.Knowledge;
using Xunit;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;

namespace PaRuX.Server.Tests;

public sealed class StandalonePresentationVisibilityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Hidden_slide_and_its_notes_are_omitted_but_visible_notes_and_live_ordinals_remain(bool macroContainer)
    {
        string temporary = Directory.CreateTempSubdirectory("parux-visible-deck-").FullName;
        try
        {
            string path = Path.Combine(temporary, macroContainer ? "agenda.pptm" : "agenda.pptx");
            using (var document = PresentationDocument.Create(path, macroContainer
                       ? PresentationDocumentType.MacroEnabledPresentation : PresentationDocumentType.Presentation))
            {
                PresentationPart presentation = document.AddPresentationPart();
                // Physical part insertion order differs from live presentation order.
                SlidePart third = AddSlide(presentation, "Visible discussion.", "Visible follow-up note.", show: true);
                SlidePart hidden = AddSlide(presentation, "Hidden rehearsal slide.", "Hidden rehearsal notes.", show: false);
                _ = AddSlide(presentation, "Unreferenced part text.", "Unreferenced part notes.", show: true);
                SlidePart first = AddSlide(presentation, "Visible opening.", "Visible speaker cue.", show: null);
                presentation.Presentation = new P.Presentation(new P.SlideIdList(
                    new P.SlideId { Id = 256, RelationshipId = presentation.GetIdOfPart(first) },
                    new P.SlideId { Id = 257, RelationshipId = presentation.GetIdOfPart(hidden) },
                    new P.SlideId { Id = 258, RelationshipId = presentation.GetIdOfPart(third) }));
            }

            var extractor = new PresentationExtractor();
            Assert.True(extractor.CanHandle(path));
            ExtractedDocument indexed = StructuredDocumentExtractor.Extract(path);
            Assert.Equal(DocumentTier.Structured, indexed.Tier);
            Assert.Equal(extractor.Name, indexed.Extractor);
            Assert.False(indexed.Truncated);
            Assert.Collection(indexed.Segments,
                first =>
                {
                    Assert.Equal(1, first.Position.Slide);
                    Assert.Contains("Visible opening.", first.Text, StringComparison.Ordinal);
                    Assert.Contains("[Notes]", first.Text, StringComparison.Ordinal);
                    Assert.Contains("Visible speaker cue.", first.Text, StringComparison.Ordinal);
                },
                third =>
                {
                    Assert.Equal(3, third.Position.Slide);
                    Assert.Contains("Visible discussion.", third.Text, StringComparison.Ordinal);
                    Assert.Contains("Visible follow-up note.", third.Text, StringComparison.Ordinal);
                });
            Assert.DoesNotContain("Hidden rehearsal", indexed.FullText, StringComparison.Ordinal);
            Assert.DoesNotContain("Unreferenced part", indexed.FullText, StringComparison.Ordinal);
        }
        finally { Directory.Delete(temporary, recursive: true); }
    }

    [Theory]
    [InlineData("numeric-id")]
    [InlineData("same-slide")]
    [InlineData("missing-id")]
    [InlineData("two-lists")]
    public void Structured_refuses_ambiguous_live_slide_ordinals_before_publishing_text(string defect)
    {
        string temporary = Directory.CreateTempSubdirectory("parux-deck-identity-").FullName;
        try
        {
            string path = Path.Combine(temporary, "agenda.pptx");
            using (var document = PresentationDocument.Create(path, PresentationDocumentType.Presentation))
            {
                PresentationPart deck = document.AddPresentationPart();
                SlidePart opening = AddSlide(deck, "Current opening", "Current note", show: true);
                SlidePart longPart = AddSlide(deck, new string('x', 512), "Long slide note", show: true);
                SlidePart closing = AddSlide(deck, "Current closing", "Closing note", show: true);
                var later = new P.SlideId
                {
                    Id = defect == "numeric-id" ? 256U : 258U,
                    RelationshipId = deck.GetIdOfPart(defect == "same-slide" ? opening : closing)
                };
                if (defect == "missing-id") later.Id = null;
                var first = new P.SlideIdList(
                    new P.SlideId { Id = 256, RelationshipId = deck.GetIdOfPart(opening) },
                    new P.SlideId { Id = 257, RelationshipId = deck.GetIdOfPart(longPart) });
                if (defect != "two-lists") first.Append(later);
                deck.Presentation = defect == "two-lists"
                    ? new P.Presentation(first, new P.SlideIdList(later))
                    : new P.Presentation(first);
            }

            byte[] fingerprint = File.ReadAllBytes(path);
            // The contradiction may come after a valid prefix and the text budget.
            foreach (long limit in new long[] { 70, 4096 })
                Assert.Throws<InvalidDataException>(() =>
                    new PresentationExtractor().Extract(path, new ExtractionLimits(MaxCharacters: limit), default));
            Assert.Throws<InvalidDataException>(() => PresentationSdkText.ExtractWithoutNotes(path, 4096, default));
            Assert.Equal(fingerprint, File.ReadAllBytes(path));
        }
        finally { Directory.Delete(temporary, recursive: true); }
    }

    [Fact]
    public void Standalone_body_keeps_owned_shapes_groups_and_table_cells_but_not_hidden_owners()
    {
        string temporary = Directory.CreateTempSubdirectory("parux-owned-drawing-").FullName;
        try
        {
            string path = Path.Combine(temporary, "agenda.pptx");
            using (var document = PresentationDocument.Create(path, PresentationDocumentType.Presentation))
            {
                PresentationPart presentation = document.AddPresentationPart();
                SlidePart part = AddSlide(presentation, "Visible top-level shape.", "Intentional visible-slide note.", show: true);
                var tree = part.Slide!.CommonSlideData!.ShapeTree!;
                tree.Append(
                    DrawingShape(3, "Hidden stand-alone shape.", hidden: true),
                    Group(4, hidden: false,
                        DrawingShape(5, "Visible grouped shape."),
                        Group(6, hidden: false, DrawingShape(7, "Visible deeper shape.")),
                        Group(8, hidden: true, DrawingShape(9, "Hidden group child."))),
                    GraphicTable(10, "Visible inline table cell.", "Covered table position.", hidden: false),
                    GraphicTable(11, "Hidden frame cell.", "Hidden covered frame position.", hidden: true));
                presentation.Presentation = new P.Presentation(new P.SlideIdList(
                    new P.SlideId { Id = 256, RelationshipId = presentation.GetIdOfPart(part) }));
            }

            ExtractedDocument indexed = StructuredDocumentExtractor.Extract(path);
            Assert.Equal(DocumentTier.Structured, indexed.Tier);
            Assert.False(indexed.Truncated);
            Assert.Null(indexed.Note);
            DocumentSegment slide = Assert.Single(indexed.Segments);
            Assert.Equal(1, slide.Position.Slide);
            Assert.Equal(string.Join(Environment.NewLine,
                "Visible top-level shape.",
                "Visible grouped shape.",
                "Visible deeper shape.",
                "Visible inline table cell.",
                "[Notes]",
                "Intentional visible-slide note."), slide.Text);
        }
        finally { Directory.Delete(temporary, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Notes_use_only_verified_visible_drawing_owners(bool macroContainer)
    {
        using var root = new NotesFixtureFolder();
        string path = Path.Combine(root.FullName, macroContainer ? "agenda.pptm" : "agenda.pptx");
        using (var document = PresentationDocument.Create(path, macroContainer
                   ? PresentationDocumentType.MacroEnabledPresentation : PresentationDocumentType.Presentation))
        {
            var deck = document.AddPresentationPart();
            var slide = AddSlide(deck, "Slide opening.", "Current speaker note.", show: true);
            var notesTree = slide.NotesSlidePart!.NotesSlide!.CommonSlideData!.ShapeTree!;
            var visible = DrawingShape(6, "unused");
            visible.TextBody!.RemoveAllChildren<A.Paragraph>();
            visible.TextBody.Append(new A.Paragraph(new A.Run(new A.Text("Group ")),
                new A.Run(new A.Text("speaker note."))));
            notesTree.Append(DrawingShape(3, "Hidden speaker box.", hidden: true),
                Group(4, hidden: true, DrawingShape(5, "Hidden speaker group.")),
                Group(7, hidden: false, visible),
                GraphicTable(8, "Verified note table.", "Covered note table.", hidden: false));
            deck.Presentation = new P.Presentation(new P.SlideIdList(
                new P.SlideId { Id = 256, RelationshipId = deck.GetIdOfPart(slide) }));
        }

        byte[] source = File.ReadAllBytes(path);
        ExtractedDocument indexed = new PresentationExtractor().Extract(path, ExtractionLimits.Default, default);
        var segment = Assert.Single(indexed.Segments);
        Assert.Equal(1, segment.Position.Slide);
        Assert.Equal(string.Join(Environment.NewLine, "Slide opening.", "[Notes]",
            "Current speaker note.", "Group speaker note.", "Verified note table."), segment.Text);
        Assert.DoesNotContain("speaker note", PresentationSdkText.ExtractWithoutNotes(path, 4096, default));
        Assert.False(indexed.Truncated);
        Assert.Equal(source, File.ReadAllBytes(path));
    }

    private sealed class NotesFixtureFolder : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-owned-notes-");
        public string FullName => _root.FullName;
        public void Dispose() => _root.Delete(recursive: true);
    }

    [Fact]
    public async Task Authored_runs_and_break_reach_direct_structured_archive_and_exact_index_without_hidden_text()
    {
        string root = Directory.CreateTempSubdirectory("parux-authored-slide-text-").FullName;
        try
        {
            string source = Directory.CreateDirectory(Path.Combine(root, "docs")).FullName;
            string directPath = Path.Combine(source, "agenda.pptx");
            using (var document = PresentationDocument.Create(directPath, PresentationDocumentType.Presentation))
            {
                var presentation = document.AddPresentationPart();
                SlidePart visible = AddSlide(presentation, "initial shape text", "Visible note kept by Structured.", show: true);
                SlidePart hidden = AddSlide(presentation, "unpublished rehearsal", "unpublished note", show: false);
                _ = AddSlide(presentation, "unlisted planning notes", "unlisted speaker note", show: true);
                var tree = visible.Slide!.CommonSlideData!.ShapeTree!;
                var body = tree.Elements<P.Shape>().Single().GetFirstChild<P.TextBody>()!;
                body.RemoveAllChildren<A.Paragraph>();
                body.Append(AuthoredParagraph(), new A.Paragraph(new A.Run(new A.Text("Second paragraph."))));
                tree.Append(DrawingShape(10, "concealed text box", hidden: true));
                presentation.Presentation = new P.Presentation(new P.SlideIdList(
                    new P.SlideId { Id = 256, RelationshipId = presentation.GetIdOfPart(visible) },
                    new P.SlideId { Id = 257, RelationshipId = presentation.GetIdOfPart(hidden) }));
            }

            const string expected = "release PLAN-7\nfollow-up line.\nSecond paragraph.";
            static string Normalized(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);
            string direct = PaRuX.Server.DocumentTextExtractor.Extract(directPath, default);
            Assert.Equal("[Slide 1]\n" + expected, Normalized(direct).TrimEnd());
            Assert.Empty(PresentationSdkText.ExtractWithoutNotes(directPath, 1, default));
            var structured = StructuredDocumentExtractor.Extract(directPath);
            var slide = Assert.Single(structured.Segments);
            Assert.Equal(1, slide.Position.Slide);
            Assert.Equal(expected + "\n[Notes]\nVisible note kept by Structured.", Normalized(slide.Text));
            Assert.False(structured.Truncated);

            string archivePath = Path.Combine(source, "presentation.zip");
            using (var zip = ZipFile.Open(archivePath, ZipArchiveMode.Create))
                zip.CreateEntryFromFile(directPath, "agenda.pptx", CompressionLevel.NoCompression);
            var archived = StructuredDocumentExtractor.Extract(archivePath);
            Assert.Contains(archived.Segments, segment =>
                segment.Position.ArchiveMemberPath.Contains("agenda.pptx") &&
                segment.Position.Heading?.Contains("ppt/slides/slide1.xml", StringComparison.Ordinal) == true &&
                Normalized(segment.Text).Contains(expected, StringComparison.Ordinal));
            Assert.DoesNotContain("Visible note kept by Structured", archived.FullText);
            foreach (string sentinel in new[] { "unpublished", "unlisted", "concealed" })
            {
                Assert.DoesNotContain(sentinel, direct);
                Assert.DoesNotContain(sentinel, structured.FullText);
                Assert.DoesNotContain(sentinel, archived.FullText);
            }

            using var index = new KnowledgeIndex(Path.Combine(root, "knowledge.db"));
            await index.IndexFolderAsync("fixture", source);
            var hits = index.Search("release PLAN-7", KnowledgeSearchMode.Exact, 10, ["fixture"]);
            Assert.Contains(hits, hit => hit.FileName == "agenda.pptx" && hit.Position.Slide == 1);
            Assert.Contains(hits, hit => hit.FileName == "presentation.zip" &&
                hit.Position.ArchiveMemberPath.Contains("agenda.pptx"));
            Assert.Empty(index.Search("concealed text box", KnowledgeSearchMode.Exact, 10, ["fixture"]));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Run_and_paragraph_terminators_never_exceed_the_remaining_output_budget()
    {
        var slide = new P.Slide(Common("First."));
        var body = slide.CommonSlideData!.ShapeTree!.Elements<P.Shape>().Single().GetFirstChild<P.TextBody>()!;
        body.Append(AuthoredParagraph());
        string first = "First." + Environment.NewLine;
        string last = "release PLAN-7" + Environment.NewLine + "follow-up line." + Environment.NewLine;
        foreach (int budget in new[] { 0, 1, first.Length + 1, first.Length + last.Length - 1, first.Length + last.Length })
        {
            bool truncated = false, unverified = false;
            var builder = new StringBuilder();
            PresentationSdkText.WriteOwnedDrawingText(slide, builder, budget, ref truncated, ref unverified, default);
            Assert.False(unverified);
            Assert.True(builder.Length <= budget);
            Assert.Equal(budget < first.Length + last.Length, truncated);
            Assert.Equal(budget < first.Length ? "" : budget < first.Length + last.Length ? first : first + last,
                builder.ToString());
        }
    }

    private static A.Paragraph AuthoredParagraph() => new(
        new A.Run(new A.RunProperties { Bold = true }, new A.Text("re")),
        new A.Run(new A.Text("lease")),
        new A.Run(new A.RunProperties { Italic = true }, new A.Text(" ")),
        new A.Field(new A.Text("PLAN-7")) { Id = "{D1C8A6B8-08EF-43B2-8140-324225D40271}", Type = "slideNum" },
        new A.Break(),
        new A.Run(new A.Text("follow-up line.")));

    private static P.Shape DrawingShape(uint id, string text, bool hidden = false) => new(
        new P.NonVisualShapeProperties(new P.NonVisualDrawingProperties { Id = id, Name = "Fixture shape", Hidden = hidden },
            new P.NonVisualShapeDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
        new P.ShapeProperties(), new P.TextBody(new A.BodyProperties(), new A.ListStyle(),
            new A.Paragraph(new A.Run(new A.Text(text)))));

    private static P.GroupShape Group(uint id, bool hidden, params OpenXmlElement[] children)
    {
        var group = new P.GroupShape(
            new P.NonVisualGroupShapeProperties(new P.NonVisualDrawingProperties { Id = id, Name = "Fixture group", Hidden = hidden },
                new P.NonVisualGroupShapeDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
            new P.GroupShapeProperties());
        group.Append(children);
        return group;
    }

    private static P.GraphicFrame GraphicTable(uint id, string visible, string covered, bool hidden)
    {
        static A.TableCell Cell(string text) => new(new A.TextBody(new A.BodyProperties(), new A.ListStyle(),
            new A.Paragraph(new A.Run(new A.Text(text)))), new A.TableCellProperties());
        A.TableCell left = Cell(visible), right = Cell(covered);
        left.GridSpan = 2;
        right.HorizontalMerge = true;
        var table = new A.Table(new A.TableProperties(),
            new A.TableGrid(new A.GridColumn { Width = 900000 }, new A.GridColumn { Width = 900000 }),
            new A.TableRow(left, right) { Height = 250000 });
        return new P.GraphicFrame(
            new P.NonVisualGraphicFrameProperties(new P.NonVisualDrawingProperties { Id = id, Name = "Fixture inline table", Hidden = hidden },
                new P.NonVisualGraphicFrameDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
            new P.Transform(new A.Offset { X = 0, Y = 0 }, new A.Extents { Cx = 1800000, Cy = 250000 }),
            new A.Graphic(new A.GraphicData(table) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/table" }));
    }

    private static SlidePart AddSlide(PresentationPart presentation, string body, string note, bool? show)
    {
        SlidePart part = presentation.AddNewPart<SlidePart>();
        part.Slide = new P.Slide(Common(body));
        if (show is { } flag) part.Slide.Show = flag;
        part.AddNewPart<NotesSlidePart>().NotesSlide = new P.NotesSlide(Common(note));
        return part;
    }

    private static P.CommonSlideData Common(string text) => new(new P.ShapeTree(
        new P.NonVisualGroupShapeProperties(
            new P.NonVisualDrawingProperties { Id = 1, Name = "" },
            new P.NonVisualGroupShapeDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
        new P.GroupShapeProperties(),
        new P.Shape(new P.NonVisualShapeProperties(new P.NonVisualDrawingProperties { Id = 2, Name = "Notes text" },
                new P.NonVisualShapeDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
            new P.ShapeProperties(), new P.TextBody(new A.BodyProperties(), new A.ListStyle(),
                new A.Paragraph(new A.Run(new A.Text(text)))))));
}
