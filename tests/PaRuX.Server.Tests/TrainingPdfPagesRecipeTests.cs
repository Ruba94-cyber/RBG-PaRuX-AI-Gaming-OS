using System.Security.Cryptography;
using System.Text.Json;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using PaRuX.Contracts;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TrainingPdfPagesRecipeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-pdf-pages-").FullName;

    [Fact]
    public async Task Inclusive_physical_pages_are_the_only_text_reviewed_and_saved()
    {
        string pdf = Source("manual.pdf", "FirstExcluded", "SecondChosen", "ThirdChosen", "FourthExcluded");
        string output = Path.Combine(_root, "managed");
        byte[] before = await File.ReadAllBytesAsync(pdf);
        var request = new TrainingPdfPagesRecipeRequest { SourcePath = pdf, FirstPage = 2, LastPage = 3 };
        var first = await Build(request, output);
        var repeated = await Build(request, output);
        Assert.Equal(2, first.FirstPage);
        Assert.Equal(3, first.LastPage);
        Assert.Equal(4, first.DocumentPageCount);
        Assert.Equal(first.SelectionSha256, repeated.SelectionSha256);
        Assert.Equal(first.Recipe!.PreviewSha256, repeated.Recipe!.PreviewSha256);
        Assert.Null(first.Recipe.TrainJsonlPath);
        Assert.DoesNotContain("FirstExcluded", string.Join(" ", first.Recipe.Preview), StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(output));
        Commit(request, first);
        var saved = await Build(request, output);
        var path = Assert.Single(Directory.GetFiles(output));
        Assert.Equal(path, saved.Recipe!.TrainJsonlPath);
        Assert.Equal(first.SelectionSha256, saved.SelectionSha256);
        Assert.Equal(first.Recipe.PreviewSha256, saved.Recipe.Sha256);
        Assert.Equal(saved.Recipe.Sha256, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))).ToLowerInvariant());
        string data = string.Join(" ", File.ReadAllLines(path).Select(line => JsonDocument.Parse(line).RootElement.GetProperty("text").GetString()));
        Assert.Contains("SecondChosen", data);
        Assert.Contains("ThirdChosen", data);
        Assert.DoesNotContain("FirstExcluded", data);
        Assert.DoesNotContain("FourthExcluded", data);
        Assert.Equal(before, await File.ReadAllBytesAsync(pdf));
    }

    [Fact]
    public async Task Identical_rows_cannot_authorize_another_range_or_a_changed_source()
    {
        string pdf = Source("repeat.pdf", "SameBody", "SameBody", "UnselectedOld");
        string output = Path.Combine(_root, "managed");
        var request = new TrainingPdfPagesRecipeRequest { SourcePath = pdf, FirstPage = 1, LastPage = 1 };
        var a = await Build(request, output);
        var b = await Build(new() { SourcePath = pdf, FirstPage = 2, LastPage = 2 }, output);
        Assert.Equal(a.Recipe!.PreviewSha256, b.Recipe!.PreviewSha256);
        Assert.NotEqual(a.SelectionSha256, b.SelectionSha256);
        Commit(request, a);
        request.FirstPage = request.LastPage = 2;
        await Assert.ThrowsAsync<InvalidDataException>(() => Build(request, output));
        request.FirstPage = request.LastPage = 1;
        Source("repeat.pdf", "SameBody", "SameBody", "ChangedUnselected");
        await Assert.ThrowsAsync<InvalidDataException>(() => Build(request, output));
        Source("different.pdf", "SameBody", "SameBody", "ChangedUnselected");
        request.SourcePath = Path.Combine(_root, "different.pdf");
        await Assert.ThrowsAsync<InvalidDataException>(() => Build(request, output));
        Assert.False(Directory.Exists(output));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(2, 1)]
    [InlineData(2, 3)]
    [InlineData(1, 401)]
    [InlineData(int.MaxValue, int.MaxValue)]
    public async Task Invalid_or_out_of_document_range_never_creates_any_output(int first, int last)
    {
        string pdf = Source("short.pdf", "One", "Two");
        string output = Path.Combine(_root, "managed");
        await Assert.ThrowsAsync<InvalidDataException>(() => Build(
            new() { SourcePath = pdf, FirstPage = first, LastPage = last }, output));
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task Malformed_digest_bad_pdf_and_cancellation_have_no_whole_document_fallback()
    {
        string pdf = Source("short.pdf", "One", "Two");
        string output = Path.Combine(_root, "managed");
        var request = new TrainingPdfPagesRecipeRequest { SourcePath = pdf, FirstPage = 1, LastPage = 1, PreviewOnly = false };
        await Assert.ThrowsAsync<InvalidDataException>(() => Build(request, output));
        var preview = await Build(new() { SourcePath = pdf, FirstPage = 1, LastPage = 1 }, output);
        Commit(request, preview);
        request.ExpectedPreviewSha256 = new string('b', 64);
        await Assert.ThrowsAsync<InvalidDataException>(() => Build(request, output));
        request.PreviewOnly = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => Build(request, output));
        request.ExpectedPreviewSha256 = request.ExpectedSelectionSha256 = null;
        File.WriteAllText(pdf, "not a PDF");
        await Assert.ThrowsAsync<InvalidDataException>(() => Build(request, output));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TrainingDocumentRecipe.BuildPdfPagesAsync(request, output, new CancellationToken(true), FixtureRead));
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task A_bounded_tail_of_a_long_document_can_be_reviewed_without_changing_the_whole_doc_rule()
    {
        string pdf = Source("long.pdf", Enumerable.Range(1, 401).Select(i => "PhysicalPage" + i).ToArray());
        var old = await TrainingDocumentRecipe.BuildAsync(new() { SourcePath = pdf }, Path.Combine(_root, "old"), CancellationToken.None);
        Assert.True(old.Truncated);
        var selected = await Build(new() { SourcePath = pdf, FirstPage = 401, LastPage = 401 }, Path.Combine(_root, "new"));
        Assert.False(selected.Recipe!.Truncated);
        Assert.Equal(401, selected.DocumentPageCount);
        Assert.Contains("PhysicalPage401", string.Join(" ", selected.Recipe.Preview));
        Assert.DoesNotContain("PhysicalPage400", string.Join(" ", selected.Recipe.Preview));
        Assert.Empty(Directory.GetDirectories(_root));
    }

    [Fact]
    public async Task Ordinary_docx_and_whole_pdf_still_use_the_existing_recipe()
    {
        string pdf = Source("whole.pdf", "FirstPageText", "SecondPageText");
        string docx = Path.Combine(_root, "normal.docx");
        using (var document = WordprocessingDocument.Create(docx, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
            document.AddMainDocumentPart().Document = new Document(new Body(
                new Paragraph(new Run(new Text(string.Concat(Enumerable.Repeat("DOCX normal body. ", 20)))))));
        var whole = await TrainingDocumentRecipe.BuildAsync(new() { SourcePath = pdf }, Path.Combine(_root, "old"), CancellationToken.None);
        var normal = await TrainingDocumentRecipe.BuildAsync(new() { SourcePath = docx }, Path.Combine(_root, "old"), CancellationToken.None);
        Assert.Contains("FirstPageText", string.Join(" ", whole.Preview));
        Assert.Contains("SecondPageText", string.Join(" ", whole.Preview));
        Assert.Contains("DOCX normal body.", Assert.Single(normal.Preview));
        Assert.Empty(Directory.GetDirectories(_root));
        await Assert.ThrowsAsync<InvalidDataException>(() => Build(
            new() { SourcePath = docx, FirstPage = 1, LastPage = 1 }, Path.Combine(_root, "new")));
    }

    private static void Commit(TrainingPdfPagesRecipeRequest request, TrainingPdfPagesRecipePreview preview)
    {
        request.PreviewOnly = false;
        request.ExpectedPreviewSha256 = preview.Recipe!.PreviewSha256;
        request.ExpectedSelectionSha256 = preview.SelectionSha256;
    }

    private static Task<TrainingPdfPagesRecipePreview> Build(TrainingPdfPagesRecipeRequest request, string output) =>
        TrainingDocumentRecipe.BuildPdfPagesAsync(request, output, CancellationToken.None, FixtureRead);

    private static byte[] FixtureRead(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var opened = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] snapshot = new byte[checked((int)opened.Length)];
        opened.ReadExactly(snapshot);
        return snapshot;
    }

    private string Source(string name, params string[] labels)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (string label in labels)
        {
            var page = builder.AddPage(595, 842);
            for (int line = 0; line < 6; line++)
                page.AddText(label + " text layer for a local training recipe " + line, 12, new PdfPoint(50, 700 - line * 20), font);
        }
        string path = Path.Combine(_root, name);
        File.WriteAllBytes(path, builder.Build());
        return path;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
