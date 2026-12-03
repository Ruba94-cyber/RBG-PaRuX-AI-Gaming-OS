using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Xunit;
using A = DocumentFormat.OpenXml.Drawing;
using Ppt = DocumentFormat.OpenXml.Presentation;

namespace PaRuX.Server.Tests;

public sealed class ClassicPptxLiveSlideTests
{
    [Fact]
    public void Direct_text_follows_presentation_order_and_omits_hidden_unlisted_slides_and_notes()
    {
        string directory = Directory.CreateTempSubdirectory("parux-classic-pptx-").FullName;
        try
        {
            string deck = Path.Combine(directory, "fixture.PPTX");
            WriteDeck(deck);
            string text = DocumentTextExtractor.Extract(deck, CancellationToken.None);
            Assert.Equal(new[] { "[Slide 1]", "communitycalendar public schedule", "[Slide 3]", "gardenmeeting visible timetable" },
                text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    internal static void WriteDeck(string path)
    {
        using var document = PresentationDocument.Create(path, PresentationDocumentType.Presentation);
        var deck = document.AddPresentationPart();
        var last = deck.AddNewPart<SlidePart>();
        last.Slide = new Ppt.Slide(Body("gardenmeeting visible timetable"));
        last.AddNewPart<NotesSlidePart>().NotesSlide = new Ppt.NotesSlide(Body("speakerscratch directions"));
        var hidden = deck.AddNewPart<SlidePart>();
        hidden.Slide = new Ppt.Slide(Body("privateagenda planning")) { Show = false };
        var first = deck.AddNewPart<SlidePart>();
        var firstBody = Body("communitycalendar public schedule");
        var omitted = (Ppt.Shape)Body("hiddenobject rehearsal notes").GetFirstChild<Ppt.ShapeTree>()!
            .GetFirstChild<Ppt.Shape>()!.CloneNode(true);
        var descriptor = omitted.GetFirstChild<Ppt.NonVisualShapeProperties>()!.GetFirstChild<Ppt.NonVisualDrawingProperties>()!;
        descriptor.Id = 3U;
        descriptor.Hidden = true;
        firstBody.GetFirstChild<Ppt.ShapeTree>()!.Append(omitted);
        first.Slide = new Ppt.Slide(firstBody) { Show = true };
        var unlisted = deck.AddNewPart<SlidePart>();
        unlisted.Slide = new Ppt.Slide(Body("unlistedarchive retired agenda"));
        deck.Presentation = new Ppt.Presentation(new Ppt.SlideIdList(
            new Ppt.SlideId { Id = 256U, RelationshipId = deck.GetIdOfPart(first) },
            new Ppt.SlideId { Id = 257U, RelationshipId = deck.GetIdOfPart(hidden) },
            new Ppt.SlideId { Id = 258U, RelationshipId = deck.GetIdOfPart(last) }));
    }

    private static Ppt.CommonSlideData Body(string text) => new(new Ppt.ShapeTree(
        new Ppt.NonVisualGroupShapeProperties(
            new Ppt.NonVisualDrawingProperties { Id = 1U, Name = string.Empty },
            new Ppt.NonVisualGroupShapeDrawingProperties(), new Ppt.ApplicationNonVisualDrawingProperties()),
        new Ppt.GroupShapeProperties(),
        new Ppt.Shape(new Ppt.NonVisualShapeProperties(
                new Ppt.NonVisualDrawingProperties { Id = 2U, Name = "Fixture text" },
                new Ppt.NonVisualShapeDrawingProperties(), new Ppt.ApplicationNonVisualDrawingProperties()),
            new Ppt.ShapeProperties(), new Ppt.TextBody(new A.BodyProperties(), new A.ListStyle(),
                new A.Paragraph(new A.Run(new A.Text(text)))))));
}
