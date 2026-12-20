using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Services;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RtfIndexedEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-rtf-evidence-");

    [Theory]
    [InlineData(@"{\rtf1\ansi\uc1 start {\uc0 \u233} next \u8364? done}", "start é next € done")]
    [InlineData(@"{\rtf1\ansi\uc2 A\u233\{XB \u8364\~\_C \u233\\\}D \u233\'65\emdash E}", "AéB €C éD éE")]
    [InlineData(@"{\rtf1\ansi\uc1 {\uc4 \u233?}stay \u8364? exact}", "éstay € exact")]
    [InlineData(@"{\rtf1\ansi\uc1 \u233{visible} \u8364? exact}", "évisible € exact")]
    [InlineData(@"{\rtf1\ansi\uc1 \u233\bin3 abcE; \u-10179?\u-8704? done}", "éE; 😀 done")]
    [InlineData(@"{\rtf1\ansi\uc1 Visible{\*\generator \uc0 Hidden} \u8364? end}", "Visible € end")]
    public void Rtf_retains_visible_text_and_omits_only_applicable_unicode_fallback(string source, string visible)
    {
        string path = Write(_fixture.FullName, "manual.rtf", source);
        var extracted = StructuredDocumentExtractor.Extract(path);
        Assert.NotNull(extracted.Extractor);
        Assert.StartsWith("rtf", extracted.Extractor);
        Assert.Equal(visible, extracted.FullText.Trim());
    }

    [Theory]
    [InlineData(@"{\rtf1\ansi\uc-1 \u233? visible}")]
    [InlineData(@"{\rtf1\ansi\uc2147483648 \u233? visible}")]
    [InlineData(@"{\rtf1\ansi\u32768? visible}")]
    [InlineData(@"{\rtf1\ansi\u? visible}")]
    [InlineData(@"{\rtf1\ansi\u233\'x0 visible}")]
    [InlineData(@"{\rtf1\ansi\u233\bin20 abc}")]
    public void Incomplete_or_malformed_unicode_fallback_does_not_create_text_evidence(string source)
    {
        var extracted = StructuredDocumentExtractor.Extract(Write(_fixture.FullName, "malformed.rtf", source));
        Assert.Equal(DocumentTier.Failed, extracted.Tier);
        Assert.Empty(extracted.Segments);
    }

    [Fact]
    public async Task SQLite_retrieval_cites_the_exact_visible_Rtf_and_never_its_displaced_fallback()
    {
        string root = _fixture.CreateSubdirectory("synthetic-documents").FullName;
        string original = Write(root, "manual.rtf",
            @"{\rtf1\ansi\uc1 {\uc0 \u233} \u8364? ECU-1234 is visible.\par\uc10 \u233\{\~ECU-9999 ends here.}");
        string neighbor = Write(root, "decoy.txt", "ECU-9999 is evidence in the neighborhood document.");
        var index = new KnowledgeIndex(Path.Combine(_fixture.FullName, "knowledge.db"),
            new KnowledgeIndexOptions { ThrottleMilliseconds = 0 });

        Assert.Equal(2, (await index.IndexFolderAsync("fixture", root)).Indexed);
        var hit = Assert.Single(index.Search("ECU-1234", KnowledgeSearchMode.Exact, 10, ["fixture"]));
        Assert.Equal(original, hit.FilePath);
        Assert.Contains("manual.rtf", hit.Citation);
        Assert.Contains("é € ECU-1234", hit.Text);
        Assert.DoesNotContain("ECU-9999", hit.Text);
        Assert.Equal(neighbor, Assert.Single(index.Search("ECU-9999", KnowledgeSearchMode.Exact, 10, ["fixture"])).FilePath);
    }

    [Fact]
    public async Task Warm_Rtf_rows_are_private_until_the_same_source_is_successfully_reindexed()
    {
        const string currentTag = "rtf-unicode-fallback-v2";
        string root = _fixture.CreateSubdirectory("prior").FullName;
        string freshRoot = _fixture.CreateSubdirectory("unrelated").FullName;
        string original = Write(root, "manual.rtf", @"{\rtf1\ansi ECU-1234 is verified.}");
        string neighbor = Write(root, "independent.txt", "ECU-7777 is independently visible.");
        string unrelated = Write(freshRoot, "control.rtf", @"{\rtf1\ansi ECU-5678 remains visible.}");
        var options = new KnowledgeIndexOptions { ThrottleMilliseconds = 0 };
        string database = Path.Combine(_fixture.FullName, "warm.db");
        long oldId;
        using (var seed = new KnowledgeIndex(database, options))
        {
            Assert.Equal(2, (await seed.IndexFolderAsync("prior", root)).Indexed);
            Assert.Equal(1, (await seed.IndexFolderAsync("fresh", freshRoot)).Indexed);
            oldId = Assert.Single(seed.FindFiles("manual.rtf", ["prior"])).Id;
        }

        // Emulate an actual old on-disk database and retrieve through the
        // production schema upgrade, not a freshly constructed empty index.
        using (var connection = Open())
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                UPDATE kn_files SET extractor='rtf' WHERE id=$id;
                DROP VIEW kn_searchable_files;
                CREATE VIEW kn_searchable_files AS SELECT * FROM kn_files;
                """;
            cmd.Parameters.AddWithValue("$id", oldId);
            cmd.ExecuteNonQuery();
        }

        using var upgraded = new KnowledgeIndex(database, options);
        Assert.Equal(oldId, Assert.Single(upgraded.FindFiles("manual.rtf", ["prior"])).Id); // metadata only
        Assert.Empty(upgraded.GetPassages(oldId));
        Assert.Empty(upgraded.Search("ECU-1234", KnowledgeSearchMode.Exact, 10, ["prior"]));
        Assert.Equal(neighbor, Assert.Single(upgraded.Search("ECU-7777", KnowledgeSearchMode.Exact, 10, ["prior"])).FilePath);
        Assert.Equal(unrelated, Assert.Single(upgraded.Search("ECU-5678", KnowledgeSearchMode.Exact, 10, ["fresh"])).FilePath);
        Assert.True(RawEvidenceRetained());
        Assert.Equal("rtf", Extractor());

        await CheckStatus("prior", "desktop", "rtf_rescan_required");
        await CheckStatus("prior", "paired", null);
        await CheckStatus("prior", "browser", null);
        await CheckStatus("fresh", "desktop", null);

        byte[] valid = File.ReadAllBytes(original);
        using (var constrained = new KnowledgeIndex(database,
            new KnowledgeIndexOptions { ThrottleMilliseconds = 0, MaxFileBytes = 16 }))
        {
            Assert.True((await constrained.IndexFolderAsync("prior", root)).Skipped > 0);
            Assert.Empty(constrained.GetPassages(oldId));
            Assert.True(RawEvidenceRetained());
            Assert.Equal("rtf", Extractor());
        }
        await CheckStatus("prior", "desktop", "rtf_rescan_required");
        File.WriteAllText(original, @"{\rtf1\ansi\u32768? ECU-1234 is not admitted.}", Encoding.ASCII);
        Assert.Equal(1, (await upgraded.IndexFolderAsync("prior", root)).Failed);
        Assert.Empty(upgraded.GetPassages(oldId));
        Assert.True(RawEvidenceRetained());
        Assert.Equal("rtf", Extractor());
        await CheckStatus("prior", "desktop", "rtf_rescan_required");

        File.WriteAllBytes(original, valid);
        string previousHash = Assert.Single(upgraded.FindFiles("manual.rtf", ["prior"])).Hash;
        bool changed = false;
        upgraded.InitialHashReadForTests = _ =>
        {
            if (changed) return;
            changed = true;
            Execute("UPDATE kn_files SET hash='fixture-superseded' WHERE id=$id;");
        };
        var superseded = await upgraded.IndexFolderAsync("prior", root, control: new IndexControl());
        upgraded.InitialHashReadForTests = null;
        Assert.True(changed);
        Assert.Equal(0, superseded.Indexed);
        Assert.Equal(1, superseded.Failed);
        Assert.Equal("fixture-superseded", Assert.Single(upgraded.FindFiles("manual.rtf", ["prior"])).Hash);
        Assert.Empty(upgraded.GetPassages(oldId));
        Assert.True(RawEvidenceRetained());
        Execute("UPDATE kn_files SET hash=$priorHash WHERE id=$id;", previousHash);

        // A failure after the old row and FTS work has begun must restore both
        // old raw projection storage and the withheld tag. RTF must not delete
        // its file row (including on the successful retry).
        Execute("CREATE TRIGGER refuse_file_delete BEFORE DELETE ON kn_files BEGIN SELECT RAISE(ABORT, 'fixture file delete'); END;");
        Execute("CREATE TRIGGER refuse_new_chunk BEFORE INSERT ON kn_chunks BEGIN SELECT RAISE(ABORT, 'fixture chunk failure'); END;");
        var rollback = await Assert.ThrowsAsync<SqliteException>(() => upgraded.IndexFolderAsync("prior", root));
        Assert.Contains("fixture chunk failure", rollback.Message, StringComparison.Ordinal);
        Assert.Equal("rtf", Extractor());
        Assert.True(RawEvidenceRetained());
        Assert.Empty(upgraded.GetPassages(oldId));
        Execute("DROP TRIGGER refuse_new_chunk;");
        Assert.Equal(1, (await upgraded.IndexFolderAsync("prior", root)).Indexed);
        Assert.Equal(currentTag, Extractor());
        Assert.Equal(oldId, Assert.Single(upgraded.FindFiles("manual.rtf", ["prior"])).Id);
        Assert.NotEmpty(upgraded.GetPassages(oldId));
        Assert.Equal(original, Assert.Single(upgraded.Search("ECU-1234", KnowledgeSearchMode.Exact, 10, ["prior"])).FilePath);
        Assert.Equal(2, (await upgraded.IndexFolderAsync("prior", root)).Unchanged);
        Assert.Equal(valid, File.ReadAllBytes(original));
        await CheckStatus("prior", "desktop", null);

        SqliteConnection Open()
        {
            var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
            c.Open();
            return c;
        }
        void Execute(string sql, string? priorHash = null)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            if (sql.Contains("$id", StringComparison.Ordinal)) cmd.Parameters.AddWithValue("$id", oldId);
            if (priorHash is not null) cmd.Parameters.AddWithValue("$priorHash", priorHash);
            cmd.ExecuteNonQuery();
        }
        string Extractor()
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT extractor FROM kn_files WHERE id=$id AND source_id='prior';";
            cmd.Parameters.AddWithValue("$id", oldId);
            return Assert.IsType<string>(cmd.ExecuteScalar());
        }
        bool RawEvidenceRetained()
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM kn_chunks WHERE file_id=$id);";
            cmd.Parameters.AddWithValue("$id", oldId);
            return (long)cmd.ExecuteScalar()! == 1;
        }
        async Task CheckStatus(string source, string owner, string? code)
        {
            using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            var http = new DefaultHttpContext { RequestServices = services };
            http.Connection.RemoteIpAddress = IPAddress.Loopback;
            http.Items["PaRuXOwner"] = owner;
            using var body = new MemoryStream();
            http.Response.Body = body;
            await KnowledgeSourceStatusResponse.Create(http, source, upgraded, job: null).ExecuteAsync(http);
            using JsonDocument document = JsonDocument.Parse(body.ToArray());
            JsonElement value = document.RootElement;
            if (code is null)
            {
                Assert.False(value.TryGetProperty("rtfCacheGuidance", out _));
                return;
            }

            var guidance = value.GetProperty("rtfCacheGuidance");
            Assert.Single(guidance.EnumerateObject());
            Assert.Equal(code, guidance.GetProperty("code").GetString());
            Assert.Equal("no-store", http.Response.Headers.CacheControl.ToString());
            Assert.DoesNotContain("manual.rtf", guidance.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain("ECU-1234", value.GetRawText(), StringComparison.Ordinal);
            var parsed = DocumentIndexStatusEvidence.Read(value, source);
            Assert.Equal("Reindex needed", DocumentIndexStatusEvidence.IdleLabel(1, 1, parsed, false));
            Assert.Contains("(RTF)", parsed.Summary(completed: false, italian: true));
        }
    }

    private static string Write(string folder, string file, string content)
    {
        string path = Path.Combine(folder, file);
        File.WriteAllText(path, content, System.Text.Encoding.ASCII);
        return path;
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(_fixture.FullName);
        _fixture.Delete(recursive: true);
    }
}
