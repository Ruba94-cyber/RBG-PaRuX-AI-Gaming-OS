using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Xml;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchiveWordRevisionTests
{
    [Theory]
    [InlineData("http://schemas.openxmlformats.org/wordprocessingml/2006/main")]
    [InlineData("http://purl.oclc.org/ooxml/wordprocessingml/main")]
    public void Indexes_retained_text_without_removed_revision_subtrees(string ns)
    {
        using var package = WordPackage(ns, """
            <w:p>
              <w:r><w:t>Start </w:t></w:r>
              <w:del w:id="1"><w:r><w:delText>Past draft</w:delText><w:br/><w:tab/></w:r></w:del>
              <w:ins w:id="2"><w:r><w:t>inserted </w:t></w:r></w:ins>
              <w:moveFrom w:id="3"><w:r><w:t>Old location </w:t><w:cr/></w:r></w:moveFrom>
              <w:moveTo w:id="4"><w:r><w:t>moved </w:t></w:r></w:moveTo>
              <w:r><w:t>here</w:t></w:r>
            </w:p>
            <w:moveFrom w:id="5"><w:p><w:r><w:t>Old block</w:t></w:r></w:p></w:moveFrom>
            <w:moveTo w:id="6"><w:p><w:r><w:t>Next paragraph</w:t></w:r></w:p></w:moveTo>
            <w:p><w:del w:id="7"/><w:r><w:t>End</w:t></w:r></w:p>
            """);
        var sink = new ExtractionSink(ExtractionLimits.Default, default)
        {
            Prefix = "pack.zip!reports/notes.docx",
            ArchiveMemberPath = ImmutableArray.Create("reports/notes.docx")
        };
        Assert.True(ArchiveWordTextReader.Read(package, sink, package.Length * 4));
        var doc = sink.Build("pack.zip", "archive");
        Assert.False(doc.Truncated);
        var segment = Assert.Single(doc.Segments);
        Assert.Equal("Start inserted moved here\nNext paragraph\nEnd", segment.Text);
        Assert.Equal("pack.zip!reports/notes.docx", segment.Position.Heading);
        Assert.Equal(new[] { "reports/notes.docx" }, segment.Position.ArchiveMemberPath.ToArray());
    }

    [Fact]
    public void Wrong_namespace_is_not_treated_as_a_word_revision()
    {
        using var package = WordPackage("http://schemas.openxmlformats.org/wordprocessingml/2006/main",
            """
            <w:p><x:del xmlns:x="urn:inert-fixture"><w:r><w:t>Retained</w:t></w:r></x:del></w:p>
            """);
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.True(ArchiveWordTextReader.Read(package, sink, package.Length * 4));
        Assert.Equal("Retained", sink.Build("pack.zip", "archive").FullText);
    }

    [Fact]
    public void Removed_content_still_obeys_depth_budget_and_validates_the_entire_part()
    {
        const string ns = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        string prefix = "<w:p><w:r><w:t>Do not publish partial text</w:t></w:r></w:p>";
        using var deep = WordPackage(ns, prefix + "<w:del>" + string.Concat(Enumerable.Repeat("<w:r>", 140))
            + string.Concat(Enumerable.Repeat("</w:r>", 140)) + "</w:del>");
        var limited = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.False(ArchiveWordTextReader.Read(deep, limited, deep.Length * 4));
        Assert.Empty(limited.Build("pack.zip", "archive").Segments);

        using var malformed = WordPackage(ns, prefix + "<w:moveFrom><w:r></w:moveFrom>");
        var invalid = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.Throws<XmlException>(() => ArchiveWordTextReader.Read(malformed, invalid, malformed.Length * 4));
        Assert.Empty(invalid.Build("pack.zip", "archive").Segments);
    }

    [Fact]
    public void Ordinary_table_and_run_whitespace_stay_searchable()
    {
        const string ns = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        using var package = WordPackage(ns, """
            <w:p><w:r><w:t>Team</w:t><w:tab/><w:t>notes</w:t><w:br/><w:t>Today</w:t></w:r></w:p>
            <w:tbl><w:tr><w:tc><w:p><w:r><w:t>Item one</w:t></w:r></w:p></w:tc></w:tr></w:tbl>
            """);
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.True(ArchiveWordTextReader.Read(package, sink, package.Length * 4));
        Assert.Equal("Team\tnotes\nToday\nItem one", sink.Build("pack.zip", "archive").FullText);
    }

    [Theory]
    [InlineData("http://schemas.openxmlformats.org/wordprocessingml/2006/main")]
    [InlineData("http://purl.oclc.org/ooxml/wordprocessingml/main")]
    public void Run_layout_separators_preserve_searchable_identifiers_and_archive_citations(string ns)
    {
        using var package = WordPackage(ns, """
            <w:p><w:r><w:t>Batch</w:t><w:ptab w:alignment="center" w:relativeTo="margin" w:leader="none"/>
            <w:t>AB</w:t><w:noBreakHyphen/><w:t>12</w:t>
            <x:noBreakHyphen xmlns:x="urn:inert-fixture"/><w:t>C</w:t></w:r>
            <w:del w:id="1"><w:r><w:ptab/><w:noBreakHyphen/></w:r></w:del>
            <w:r><w:tab/><w:t>Done</w:t></w:r></w:p>
            """);
        var sink = new ExtractionSink(ExtractionLimits.Default, default)
        {
            Prefix = "fixture.zip!test.docx", ArchiveMemberPath = ImmutableArray.Create("test.docx")
        };
        Assert.True(ArchiveWordTextReader.Read(package, sink, package.Length * 4));
        var segment = Assert.Single(sink.Build("fixture.zip", "archive").Segments);
        Assert.Equal("Batch\tAB-12C\tDone", segment.Text);
        Assert.Equal("fixture.zip!test.docx", segment.Position.Heading);
        Assert.Equal(new[] { "test.docx" }, segment.Position.ArchiveMemberPath.ToArray());
    }

    [Fact]
    public void Size_limit_and_cancellation_remain_distinct_from_a_completed_read()
    {
        const string ns = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        using var package = WordPackage(ns, "<w:del><w:r><w:delText>Earlier draft</w:delText></w:r></w:del>");
        var limited = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.False(ArchiveWordTextReader.Read(package, limited, 1));
        Assert.Equal(0L, limited.ExpandedBytes);
        Assert.Empty(limited.Build("pack.zip", "archive").Segments);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var stopped = new ExtractionSink(ExtractionLimits.Default, cancelled.Token);
        Assert.Throws<OperationCanceledException>(() => ArchiveWordTextReader.Read(package, stopped, package.Length * 4));
        Assert.Equal(0L, stopped.ExpandedBytes);
    }

    [Theory]
    [InlineData("http://schemas.openxmlformats.org/wordprocessingml/2006/main")]
    [InlineData("http://purl.oclc.org/ooxml/wordprocessingml/main")]
    public void Alternate_content_is_not_projected_as_multiple_visible_versions(string ns)
    {
        using var package = WordPackage(ns, """
            <w:p><w:r><w:t>Start </w:t></w:r>
              <mc:AlternateContent xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006">
                <mc:Choice Requires="w"><w:r><w:t>First version</w:t></w:r></mc:Choice>
                <mc:Fallback><w:r><w:t>Second version</w:t></w:r></mc:Fallback>
              </mc:AlternateContent><w:r><w:t>Finish</w:t></w:r>
            </w:p>
            <mc:AlternateContent xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006">
              <mc:Choice Requires="w"><w:p><w:r><w:t>Unresolved block</w:t></w:r></w:p></mc:Choice>
            </mc:AlternateContent>
            <w:p><mc:AlternateContent xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"/>
            <x:AlternateContent xmlns:x="urn:inert-fixture"><w:r><w:t>Unrelated namespace retained</w:t></w:r></x:AlternateContent></w:p>
            """);
        var sink = new ExtractionSink(ExtractionLimits.Default, default)
        {
            Prefix = "fixture.zip!alt.docx", ArchiveMemberPath = ImmutableArray.Create("alt.docx")
        };
        Assert.True(ArchiveWordTextReader.Read(package, sink, package.Length * 4));
        var doc = sink.Build("fixture.zip", "archive");
        var segment = Assert.Single(doc.Segments);
        Assert.Equal("Start Finish\nUnrelated namespace retained", segment.Text);
        Assert.Equal("fixture.zip!alt.docx", segment.Position.Heading);
        Assert.Equal(new[] { "alt.docx" }, segment.Position.ArchiveMemberPath.ToArray());
        Assert.Contains("AlternateContent", sink.Note);
    }

    [Fact]
    public void Alternate_content_still_obeys_depth_budget_and_validates_the_entire_part()
    {
        const string ns = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        const string prefix = """
            <w:p><w:r><w:t>Do not publish partial text</w:t></w:r></w:p>
            <mc:AlternateContent xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006">
            <mc:Choice Requires="w">
            """;
        using var deep = WordPackage(ns, prefix + string.Concat(Enumerable.Repeat("<w:r>", 140))
            + string.Concat(Enumerable.Repeat("</w:r>", 140)) + "</mc:Choice></mc:AlternateContent>");
        var limited = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.False(ArchiveWordTextReader.Read(deep, limited, deep.Length * 4));
        Assert.Empty(limited.Build("fixture.zip", "archive").Segments);

        using var malformed = WordPackage(ns, prefix + "<w:r></mc:Choice></mc:AlternateContent>");
        var invalid = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.Throws<XmlException>(() => ArchiveWordTextReader.Read(malformed, invalid, malformed.Length * 4));
        Assert.Empty(invalid.Build("fixture.zip", "archive").Segments);
    }

    [Theory]
    [InlineData("http://schemas.openxmlformats.org/wordprocessingml/2006/main")]
    [InlineData("http://purl.oclc.org/ooxml/wordprocessingml/main")]
    public void Hidden_current_runs_do_not_project_text_or_separators(string ns)
    {
        using var package = WordPackage(ns, """
            <w:p>
              <w:r><w:t>Visible</w:t><w:noBreakHyphen/></w:r>
              <w:r><w:rPr><w:vanish/></w:rPr><w:t>secret</w:t><w:tab/><w:br/></w:r>
              <w:r><w:rPr><w:vanish w:val="false"/></w:rPr><w:t>current</w:t></w:r>
              <w:r><w:rPr><w:rPrChange><w:rPr><w:vanish/></w:rPr></w:rPrChange></w:rPr><w:t> text</w:t></w:r>
              <w:r><w:t>late</w:t><w:rPr><w:vanish w:val="unknown"/></w:rPr></w:r>
              <w:r><w:rPr><w:vanish w:val="0"/><w:vanish/></w:rPr><w:t>ambiguous</w:t></w:r>
              <w:r><w:t>!</w:t></w:r>
            </w:p>
            """);
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.True(ArchiveWordTextReader.Read(package, sink, package.Length * 4));
        Assert.Equal("Visible-current text!", sink.Build("fixture.zip", "archive").FullText);
    }

    [Theory]
    [InlineData("archive-visible-legacy-mail-v9", false)]
    [InlineData("archive-visible-legacy-deflate-v10", true)]
    [InlineData("archive-visible-legacy-root-names-v11", false)]
    [InlineData("archive-visible-legacy-utf8-root-v12", true)]
    [InlineData("archive-visible-legacy-dos-root-v13", false)]
    public async Task Earlier_archived_Word_cache_is_withheld_until_rescan_without_hiding_other_archives(
        string priorVersion, bool moved)
    {
        string root = Path.Combine(Path.GetTempPath(), "parux-archive-word-" + Guid.NewGuid().ToString("N"));
        string content = Path.Combine(root, "content");
        Directory.CreateDirectory(content);
        string db = Path.Combine(root, "knowledge.db");
        string archive = Path.Combine(content, "report.zip");
        string ordinary = Path.Combine(content, "ordinary.zip");
        try
        {
            using var word = WordPackage("http://schemas.openxmlformats.org/wordprocessingml/2006/main", """
                <w:p><w:r><w:t>publishedstatement</w:t></w:r>
                <w:r><w:rPr><w:vanish/></w:rPr><w:t>privateplaceholder</w:t></w:r></w:p>
                """);
            using (ZipArchive target = ZipFile.Open(archive, ZipArchiveMode.Create))
            using (Stream member = target.CreateEntry("documents/Report.DoCx").Open())
                word.CopyTo(member);
            using (ZipArchive target = ZipFile.Open(ordinary, ZipArchiveMode.Create))
            using (var member = new StreamWriter(target.CreateEntry("notes.docx.txt").Open()))
                member.WriteLine("ordinarystatement");

            long id;
            using (var seed = new KnowledgeIndex(db))
            {
                Assert.Equal(2, (await seed.IndexFolderAsync("chosen", content)).Indexed);
                id = Assert.Single(seed.FindFiles("report.zip", ["chosen"])).Id;
            }
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db }.ToString()))
            {
                connection.Open();
                using SqliteCommand cmd = connection.CreateCommand();
                cmd.CommandText = """
                    UPDATE kn_files SET extractor=$prior;
                    UPDATE kn_chunks SET text='publishedstatement privateplaceholder'
                        WHERE file_id=$file AND archive_member_path IS NOT NULL;
                    INSERT INTO kn_fts(kn_fts) VALUES('rebuild');
                    INSERT INTO kn_tri(kn_tri) VALUES('rebuild');
                    """;
                cmd.Parameters.AddWithValue("$prior", priorVersion);
                cmd.Parameters.AddWithValue("$file", id);
                cmd.ExecuteNonQuery();
            }
            using var index = new KnowledgeIndex(db);
            Assert.True(index.HasWithheldArchiveRows("chosen"));
            Assert.Empty(index.GetPassages(id));
            Assert.Empty(index.Search("privateplaceholder", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
            Assert.Single(index.Search("ordinarystatement", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));

            if (moved)
            {
                string renamed = Path.Combine(content, "moved.zip");
                File.Move(archive, renamed);
                archive = renamed;
            }
            IndexProgress rescan = await index.IndexFolderAsync("chosen", content);
            Assert.True(rescan.Indexed == 1, $"{rescan}; {string.Join("; ", index.Problems("chosen"))}");
            Assert.False(index.HasWithheldArchiveRows("chosen"));
            Assert.Equal(archive, Assert.Single(index.Search("publishedstatement", KnowledgeSearchMode.Lexical,
                sourceIds: ["chosen"])).FilePath);
            Assert.Empty(index.Search("privateplaceholder", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
            Assert.Single(index.Search("ordinarystatement", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static MemoryStream WordPackage(string ns, string body)
    {
        var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntry("[Content_Types].xml");
            using var xml = new StreamWriter(zip.CreateEntry("word/document.xml", CompressionLevel.NoCompression).Open(), new UTF8Encoding(false));
            xml.Write($"""<w:document xmlns:w="{ns}"><w:body>{body}</w:body></w:document>""");
        }
        bytes.Position = 0;
        return bytes;
    }
}
