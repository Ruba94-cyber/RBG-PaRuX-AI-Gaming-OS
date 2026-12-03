using DocumentFormat.OpenXml.Packaging;
using Xunit;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;

namespace PaRuX.Server.Tests;

public sealed class DesktopPptxAttachmentVisibilityTests
{
    [Fact]
    public async Task Desktop_attachment_and_classic_server_extract_only_live_owned_text_without_notes()
    {
        string directory = Directory.CreateTempSubdirectory("parux-desktop-pptx-").FullName;
        try
        {
            string deck = Path.Combine(directory, "fixture.PPTX");
            ClassicPptxLiveSlideTests.WriteDeck(deck);
            AddGroupedText(deck);
            byte[] original = File.ReadAllBytes(deck);
            string attached = await PaRuX.Services.DocumentTextExtractor.ExtractAsync(deck, CancellationToken.None);
            Assert.Equal(new[] { "[Slide 1]", "communitycalendar public schedule", "Visible grouped reminder", "[Slide 3]", "gardenmeeting visible timetable" },
                attached.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
            Assert.Equal(DocumentTextExtractor.Extract(deck, CancellationToken.None), attached);
            Assert.Equal(original, File.ReadAllBytes(deck));

            string plain = Path.Combine(directory, "notes.txt");
            await File.WriteAllTextAsync(plain, "Plain attachment content.");
            Assert.Equal("Plain attachment content.",
                await PaRuX.Services.DocumentTextExtractor.ExtractAsync(plain, CancellationToken.None));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                PaRuX.Services.DocumentTextExtractor.ExtractAsync(deck, new CancellationToken(canceled: true)));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static void AddGroupedText(string path)
    {
        using var document = PresentationDocument.Open(path, true);
        var deck = document.PresentationPart!;
        var first = deck.Presentation!.SlideIdList!.Elements<P.SlideId>().First();
        var slide = (SlidePart)deck.GetPartById(first.RelationshipId!.Value!);
        var tree = slide.Slide!.CommonSlideData!.ShapeTree!;
        var template = tree.Elements<P.Shape>().First();
        tree.Append(Group(4, hidden: true, "Hidden group reminder"), Group(6, hidden: false, "Visible grouped reminder"));

        P.GroupShape Group(uint id, bool hidden, string text)
        {
            var child = (P.Shape)template.CloneNode(true);
            child.NonVisualShapeProperties!.NonVisualDrawingProperties!.Id = id + 1U;
            child.Descendants<A.Text>().Single().Text = text;
            return new(new P.NonVisualGroupShapeProperties(
                    new P.NonVisualDrawingProperties { Id = id, Name = "Fixture group", Hidden = hidden },
                    new P.NonVisualGroupShapeDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
                new P.GroupShapeProperties(), child);
        }
    }
}
