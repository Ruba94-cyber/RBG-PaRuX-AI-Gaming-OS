using System.IO.Compression;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StructuredDocumentChatReadinessTests
{
    [Fact]
    public async Task Readiness_uses_only_registered_enabled_structured_searchable_passages()
    {
        string root = Directory.CreateTempSubdirectory("parux-structured-chat-ready-").FullName;
        try
        {
            string pdfFolder = Directory.CreateDirectory(Path.Combine(root, "pdf")).FullName;
            string withheldFolder = Directory.CreateDirectory(Path.Combine(root, "withheld")).FullName;
            string emptyFolder = Directory.CreateDirectory(Path.Combine(root, "empty")).FullName;
            string dbPath = Path.Combine(root, "structured.db");
            var rag = new RagStore(new EmbeddingService(Path.Combine(root, "no-model")), null, Path.Combine(root, "classic"));
            var index = new KnowledgeIndex(dbPath);
            using var svc = new KnowledgeJobService(rag, new KnowledgeSettingsStore(Path.Combine(root, "settings.json")),
                index: index, ocr: new UnavailableOcrEngine("fixture"));

            Assert.Equal("no_sources", svc.GetDocumentChatReadiness("all", []));
            var pdf = rag.AddSource(pdfFolder);
            var withheld = rag.AddSource(withheldFolder);
            var empty = rag.AddSource(emptyFolder);
            using (var zip = ZipFile.Open(Path.Combine(withheldFolder, "ordinary.zip"), ZipArchiveMode.Create))
            using (var text = new StreamWriter(zip.CreateEntry("ordinary.txt").Open()))
                text.Write("withheldsynthetic repeatable technical settings");
            await index.IndexFolderAsync(withheld.Id, withheldFolder);
            // Old extracted passages still exist physically, but Structured retrieval excludes this obsolete extractor.
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "UPDATE kn_files SET extractor=$old WHERE source_id=$id AND extractor=$current;";
                command.Parameters.AddWithValue("$old", ArchiveExtractor.VisibleShapesName);
                command.Parameters.AddWithValue("$current", ArchiveExtractor.CurrentName);
                command.Parameters.AddWithValue("$id", withheld.Id);
                Assert.Equal(1, command.ExecuteNonQuery());
            }
            Assert.True(index.Stats(withheld.Id).chunks > 0);
            Assert.Equal("not_indexed", svc.GetDocumentChatReadiness("selected", [withheld.Id]));
            Assert.Equal("not_indexed", svc.GetDocumentChatReadiness("all", []));

            var builder = new PdfDocumentBuilder();
            var font = builder.AddStandard14Font(Standard14Font.Helvetica);
            builder.AddPage(595, 842).AddText("readystructuredpdf procedure and measurement", 12, new PdfPoint(45, 740), font);
            File.WriteAllBytes(Path.Combine(pdfFolder, "procedure.pdf"), builder.Build());
            await index.IndexFolderAsync(pdf.Id, pdfFolder);
            Assert.Equal("ready", svc.GetDocumentChatReadiness("all", []));
            Assert.Equal("ready", svc.GetDocumentChatReadiness("selected", [pdf.Id]));
            Assert.Equal("not_indexed", svc.GetDocumentChatReadiness("selected", [empty.Id]));
            Assert.Equal("invalid_scope", svc.GetDocumentChatReadiness("selected", []));
            Assert.Equal("invalid_scope", svc.GetDocumentChatReadiness("all", [empty.Id]));
            Assert.Equal("scope_unavailable", svc.GetDocumentChatReadiness("selected", [Guid.NewGuid().ToString("N")]));

            rag.SetSourceEnabled(pdf.Id, false);
            Assert.Equal("scope_unavailable", svc.GetDocumentChatReadiness("selected", [pdf.Id]));
            Assert.Equal("not_indexed", svc.GetDocumentChatReadiness("all", []));
            rag.SetSourceEnabled(pdf.Id, true);
            Assert.Equal("ready", svc.GetDocumentChatReadiness("selected", [pdf.Id]));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root, recursive: true); }
    }
}
