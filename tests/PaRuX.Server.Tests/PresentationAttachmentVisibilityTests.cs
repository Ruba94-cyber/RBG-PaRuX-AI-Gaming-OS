using System.IO.Compression;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using PaRuX.Server.Knowledge;
using Xunit;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;

namespace PaRuX.Server.Tests;

public sealed class PresentationAttachmentVisibilityTests
{
    [Theory]
    [InlineData(false, EmailExtractor.CurrentName)]
    [InlineData(true, ArchiveExtractor.CurrentName)]
    public void Ordinary_email_attachment_keeps_visible_notes_and_excludes_hidden_slide_content(
        bool nestedInArchive, string expectedExtractionVersion)
    {
        string workspace = Directory.CreateTempSubdirectory("parux-visible-mail-deck-").FullName;
        try
        {
            string path = Path.Combine(workspace, nestedInArchive ? "agenda.zip" : "message.eml");
            string mail = OrdinaryMessage(CreateDeck());
            if (nestedInArchive)
            {
                using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
                using var writer = new StreamWriter(zip.CreateEntry("topics.eml").Open());
                writer.Write(mail);
            }
            else File.WriteAllText(path, mail);

            byte[] unchanged = File.ReadAllBytes(path);
            ExtractedDocument document = StructuredDocumentExtractor.Extract(path);
            Assert.Equal(expectedExtractionVersion, document.Extractor);
            Assert.Contains("Ordinary mail introduction", document.FullText);
            Assert.Contains("Public agenda opening", document.FullText);
            Assert.Contains("Visible presenter cue", document.FullText);
            Assert.DoesNotContain("Hidden rehearsal agenda", document.FullText);
            Assert.DoesNotContain("Hidden rehearsal cue", document.FullText);
            Assert.Equal(unchanged, File.ReadAllBytes(path));
            Assert.Equal(path, Assert.Single(Directory.EnumerateFileSystemEntries(workspace)));
        }
        finally { Directory.Delete(workspace, recursive: true); }
    }

    internal static string OrdinaryMessage(byte[] presentation, string attachmentName = "agenda.pptx")
    {
        const string boundary = "parux-fixture-ordinary-mime";
        string attachment = Convert.ToBase64String(presentation, Base64FormattingOptions.InsertLineBreaks);
        string mimeType = attachmentName.EndsWith(".ppt", StringComparison.OrdinalIgnoreCase)
            ? "application/vnd.ms-powerpoint" : "application/vnd.openxmlformats-officedocument.presentationml.presentation";
        return "From: adafix@example.invalid\r\nTo: fixture@example.invalid\r\nSubject: Ordinary agenda\r\n" +
               "MIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=" + boundary + "\r\n\r\n" +
               "--" + boundary + "\r\nContent-Type: text/plain; charset=utf-8\r\n\r\n" +
               "Ordinary mail introduction\r\n" +
               "--" + boundary + "\r\nContent-Type: " + mimeType + "; name=" + attachmentName + "\r\n" +
               "Content-Disposition: attachment; filename=" + attachmentName + "\r\nContent-Transfer-Encoding: base64\r\n\r\n" +
               attachment + "\r\n--" + boundary + "--\r\n";
    }

    private static byte[] CreateDeck()
    {
        using var bytes = new MemoryStream();
        using (var document = PresentationDocument.Create(bytes, PresentationDocumentType.Presentation))
        {
            var presentation = document.AddPresentationPart();
            SlidePart visible = AddSlide(presentation, "Public agenda opening", "Visible presenter cue", true);
            SlidePart hidden = AddSlide(presentation, "Hidden rehearsal agenda", "Hidden rehearsal cue", false);
            presentation.Presentation = new P.Presentation(new P.SlideIdList(
                new P.SlideId { Id = 256U, RelationshipId = presentation.GetIdOfPart(visible) },
                new P.SlideId { Id = 257U, RelationshipId = presentation.GetIdOfPart(hidden) }));
        }

        return bytes.ToArray();
    }

    private static SlidePart AddSlide(PresentationPart presentation, string body, string note, bool show)
    {
        var slide = presentation.AddNewPart<SlidePart>();
        slide.Slide = new P.Slide(Content(body)) { Show = show };
        slide.AddNewPart<NotesSlidePart>().NotesSlide = new P.NotesSlide(Content(note));
        return slide;
    }

    private static P.CommonSlideData Content(string text) => new(new P.ShapeTree(
        new P.NonVisualGroupShapeProperties(new P.NonVisualDrawingProperties { Id = 1U, Name = string.Empty },
            new P.NonVisualGroupShapeDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
        new P.GroupShapeProperties(),
        new P.Shape(new P.NonVisualShapeProperties(new P.NonVisualDrawingProperties { Id = 2U, Name = "Fixture text" },
                new P.NonVisualShapeDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
            new P.ShapeProperties(),
            new P.TextBody(new A.BodyProperties(), new A.ListStyle(), new A.Paragraph(new A.Run(new A.Text(text)))))));
}
