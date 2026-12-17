using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableRevisionNoticeTests
{
    [Theory]
    [InlineData("Add a centered 5 mm through hole", "5 mm through hole", "Foro passante da 5 mm")]
    [InlineData("Rimuovi l’ultimo foro passante aggiunto", "through hole was removed", "è stato rimosso")]
    [InlineData("Restore the original height", "original height was restored", "iniziale è stata ripristinata")]
    [InlineData("Imposta l’altezza a 42 mm", "42 mm was verified", "42 mm è stata verificata")]
    [InlineData("Make it 2 mm shorter", "2 mm shorter", "più bassa di 2 mm")]
    [InlineData("Alzalo di 3 mm", "3 mm taller", "più alta di 3 mm")]
    [InlineData("Fallo più alto", "increased by 10%", "aumentata del 10%")]
    [InlineData("Unrecognized future revision", "separate STL copy", "copia separata")]
    public void Successful_revision_describes_only_its_submitted_operation(string request, string english, string italian)
    {
        Assert.Contains(english, ChatPrintableRevisionPolicy.DescribeCompletedRevision(request, (en, _) => en));
        Assert.Contains(italian, ChatPrintableRevisionPolicy.DescribeCompletedRevision(request, (_, it) => it));
    }

    [Theory]
    [InlineData("Add a 5 mm through hole")]
    [InlineData("Aggiungi un foro passante da 5 mm")]
    [InlineData("Add a centered 25 mm through hole")]
    public void Unplaced_or_unsupported_bore_does_not_claim_position_or_geometry(string request)
    {
        Assert.Equal("A separate STL copy was created.",
            ChatPrintableRevisionPolicy.DescribeCompletedRevision(request, (en, _) => en));
        Assert.Equal("È stata creata una copia separata dello STL.",
            ChatPrintableRevisionPolicy.DescribeCompletedRevision(request, (_, it) => it));
    }

    [Fact]
    public void Saved_ordinary_chat_revision_uses_the_captured_instruction_not_a_generic_height_claim()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int dispatched = view.IndexOf("await DesignOrRevisePrintableAsync(request, revisionSource, submittedRevision is not null, cts.Token)", StringComparison.Ordinal);
        int captured = view.IndexOf("string? submittedRevision = request.PrintableRevisionTargetId is null ? null : request.Content;", StringComparison.Ordinal);
        int report = view.IndexOf("DescribeCompletedRevision(submittedRevision, T)", StringComparison.Ordinal);
        Assert.True(captured >= 0 && dispatched > captured && report > dispatched);
        Assert.DoesNotContain("Height increased by 10% without redrawing the object.", view);
    }
}
