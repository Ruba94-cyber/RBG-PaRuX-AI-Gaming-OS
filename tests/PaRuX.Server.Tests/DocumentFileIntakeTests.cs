using PaRuX.Server.Knowledge;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentFileIntakeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-doc-intake-");

    [Fact]
    public async Task Selected_notes_are_copied_and_searchable_without_indexing_their_parent()
    {
        string parent = _root.CreateSubdirectory("source").FullName;
        string managed = Path.Combine(_root.FullName, "knowledge", "dropped-documents");
        string selected = Path.Combine(parent, "selected.txt");
        string neighbor = Path.Combine(parent, "neighbor.txt");
        string empty = Path.Combine(parent, "empty.txt");
        string unsupported = Path.Combine(parent, "candidate.exe");
        File.WriteAllText(selected, "PART_2026_663 directs the operator to verify the local lamp inventory.");
        File.WriteAllText(neighbor, "PART_2026_664 is not selected.");
        File.WriteAllText(empty, "");
        File.WriteAllText(unsupported, "Not a supported document.");
        byte[] original = File.ReadAllBytes(selected);

        var staged = DocumentFileIntake.Stage([selected, empty, unsupported], managed, new DocumentFileImportVisit().Capture());

        Assert.Equal(new DocumentFileIntakeResult(1, 2), staged);
        Assert.Equal(original, File.ReadAllBytes(selected));
        Assert.Equal("selected.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(managed))));
        using var index = new KnowledgeIndex(Path.Combine(_root.FullName, "documents.db"));
        await index.IndexFolderAsync("selected-fixture", managed);
        var hit = Assert.Single(index.Search("PART_2026_663", KnowledgeSearchMode.Exact));
        Assert.StartsWith("selected.txt,", hit.Citation);
        Assert.Contains("verify the local lamp inventory", hit.Text);
        Assert.Empty(index.Search("PART_2026_664", KnowledgeSearchMode.Exact));
    }

    [Fact]
    public void A_retired_visit_cannot_copy_into_a_new_or_existing_collection()
    {
        var visit = new DocumentFileImportVisit();
        var oldVisit = visit.Capture();
        visit.Retire();
        var newVisit = visit.Capture();
        string selected = Path.Combine(_root.FullName, "ordinary.txt");
        string managed = Path.Combine(_root.FullName, "managed");
        File.WriteAllText(selected, "Selected input");

        Assert.Equal(default, DocumentFileIntake.Stage([selected], managed, oldVisit));
        Assert.False(Directory.Exists(managed));
        Assert.Equal(new DocumentFileIntakeResult(1, 0), DocumentFileIntake.Stage([selected], managed, newVisit));
        Assert.Equal(default, DocumentFileIntake.Stage([selected], managed, oldVisit));
        Assert.Single(Directory.GetFiles(managed));
    }

    [Fact]
    public void Existing_same_name_copies_are_not_overwritten()
    {
        string selected = Path.Combine(_root.FullName, "note.txt");
        string managed = _root.CreateSubdirectory("managed").FullName;
        File.WriteAllText(selected, "new content");
        File.WriteAllText(Path.Combine(managed, "note.txt"), "previous content");

        Assert.Equal(new DocumentFileIntakeResult(1, 0), DocumentFileIntake.Stage([selected], managed, new DocumentFileImportVisit().Capture()));
        Assert.Equal("previous content", File.ReadAllText(Path.Combine(managed, "note.txt")));
        Assert.Equal("new content", File.ReadAllText(Path.Combine(managed, "note (1).txt")));
    }

    [Theory]
    [InlineData(0, "Indexing was not confirmed", "L’indicizzazione non è stata confermata")]
    [InlineData(1, "indexing was not requested", "non è stata richiesta l’indicizzazione")]
    [InlineData(2, "Wait for the folder status", "Attendi lo stato della cartella")]
    public void Copy_status_does_not_claim_the_index_has_finished(int state, string english, string italian)
    {
        var result = new DocumentFileIntakeResult(1, 1);
        Assert.Contains(english, result.Summary((DocumentFileIndexRequest)state, false));
        Assert.Contains(italian, result.Summary((DocumentFileIndexRequest)state, true));
    }

    [Theory]
    [InlineData(@"c:\Documents\notes.txt", @"\\?\C:\Documents\notes.txt", true)]
    [InlineData(@"C:\Documents\notes.txt", @"\\?\C:\Documents\other.txt", false)]
    [InlineData(@"C:\Documents\notes.txt", @"\\?\D:\Documents\notes.txt", false)]
    [InlineData(@"C:\Documents\notes.txt", @"\\?\C:\Documents\Notes.txt", false)]
    [InlineData(@"C:\Documents\notes.txt:metadata", @"\\?\C:\Documents\notes.txt:metadata", false)]
    [InlineData(@"C:\Documents\notes.txt", @"\\?\UNC\host\share\Documents\notes.txt", false)]
    public void Only_the_exact_normalized_ordinary_final_path_is_accepted(string requested, string final, bool accepted)
    {
        Assert.Equal(accepted, DocumentFileIntake.MatchesWindowsFinalPath(requested, final));
    }

    [Fact]
    public void Copy_retires_between_chunks_instead_of_finishing_an_old_selection()
    {
        byte[] bytes = Enumerable.Repeat((byte)19, 100_000).ToArray();
        using var source = new MemoryStream(bytes);
        using var target = new MemoryStream();
        Assert.False(DocumentFileIntake.CopyExactly(source, target, bytes.Length, () => target.Length == 0));
        Assert.InRange(target.Length, 1, 65_536);
        Assert.Equal(source.Position, target.Length);
    }

    [Fact]
    public void Exact_copy_detects_changed_reported_length_without_reading_extra_bytes()
    {
        byte[] bytes = Enumerable.Repeat((byte)42, 100_000).ToArray();
        using var source = new ChangingLengthStream(bytes);
        using var target = new MemoryStream();
        Assert.False(DocumentFileIntake.CopyExactly(source, target, bytes.Length, () => true));
        Assert.Equal(bytes.Length, source.Position);
        Assert.Equal(bytes, target.ToArray());
    }

    [Fact]
    public void Empty_over_limit_and_admission_length_mismatch_never_read()
    {
        using var source = new MemoryStream(new byte[8]);
        using var target = new MemoryStream();
        Assert.False(DocumentFileIntake.CopyExactly(source, target, 0, () => true));
        Assert.False(DocumentFileIntake.CopyExactly(source, target, DocumentFileIntake.MaximumBytes + 1, () => true));
        Assert.False(DocumentFileIntake.CopyExactly(source, target, 7, () => true));
        Assert.Equal(0, source.Position);
        Assert.Equal(0, target.Length);
        Assert.True(DocumentFileIntake.CopyExactly(source, target, 8, () => true));
        Assert.Equal(8, target.Length);
    }

    private sealed class ChangingLengthStream(byte[] source) : MemoryStream(source)
    {
        public override long Length => base.Length + (Position == base.Length ? 1 : 0);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
