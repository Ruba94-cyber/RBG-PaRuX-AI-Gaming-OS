using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchiveCacheRescanGuidanceTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "parux-archive-guidance-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_work, "knowledge.db");

    [Theory]
    [InlineData("archive")]
    [InlineData("archive-visible-workbook-v2")]
    [InlineData("archive-typed-members-v3")]
    [InlineData("archive-visible-presentation-v4")]
    public async Task Only_loopback_desktop_owner_sees_pathless_guidance_for_requested_source(string formerExtractor)
    {
        using var index = new KnowledgeIndex(Database);
        string docs = Directory.CreateDirectory(Path.Combine(_work, "documents")).FullName;
        using (var archive = ZipFile.Open(Path.Combine(docs, "fixture-private.zip"), ZipArchiveMode.Create))
        using (var text = new StreamWriter(archive.CreateEntry("minutes.txt").Open()))
            text.Write("Ordinary local fixture notes.");
        await index.IndexFolderAsync("source", docs);
        SetFormerExtractor("source", formerExtractor);
        RecordFile("neighbor", "supported-fixture");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await using WebApplication app = builder.Build();
        app.Use(async (context, next) =>
        {
            string role = context.Request.Headers["X-Fixture-Role"].ToString();
            context.Connection.RemoteIpAddress = role == "remote-desktop" ? IPAddress.Parse("192.0.2.42") : IPAddress.Loopback;
            if (role.Length > 0) context.Items["PaRuXOwner"] = role == "remote-desktop" ? "desktop" : role;
            await next(context);
        });
        app.MapGet("/api/v1/knowledge/sources/{id}/status",
            (string id, Microsoft.AspNetCore.Http.HttpContext http) => KnowledgeSourceStatusResponse.Create(http, id, index, job: null));
        await app.StartAsync();

        using var client = app.GetTestClient();
        using (var request = Request("source", "desktop"))
        using (var response = await client.SendAsync(request))
        using (var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            response.EnsureSuccessStatusCode();
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("job").ValueKind);
            Assert.Equal(1, json.RootElement.GetProperty("files").GetInt32());
            Assert.Empty(json.RootElement.GetProperty("problems").EnumerateArray());
            var field = json.RootElement.GetProperty("archiveCacheGuidance");
            Assert.Equal("archive_rescan_required", field.GetProperty("code").GetString());
            Assert.Single(field.EnumerateObject());
            Assert.DoesNotContain("fixture-private", json.RootElement.GetRawText(), StringComparison.Ordinal);
        }

        await AssertLegacyShape("source", "paired");
        await AssertLegacyShape("source", "browser");
        await AssertLegacyShape("source", "remote-desktop");
        await AssertLegacyShape("source", "");
        await AssertLegacyShape("neighbor", "desktop");

        Assert.Equal(formerExtractor, ExtractorAt("source")); // GET did not reindex or mutate the old row.
        // Explicit fixture action, deliberately outside the GET handler.
        await index.IndexFolderAsync("source", docs);
        Assert.Equal(ArchiveExtractor.CurrentName, ExtractorAt("source"));
        await AssertLegacyShape("source", "desktop");

        async Task AssertLegacyShape(string id, string role)
        {
            using var request = Request(id, role);
            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(new[] { "chunks", "files", "job", "problems" },
                json.RootElement.EnumerateObject().Select(x => x.Name).OrderBy(name => name));
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("job").ValueKind);
        }
    }

    [Theory]
    [InlineData("pptx")]
    [InlineData("eml")]
    [InlineData("msg")]
    public async Task Presentation_cache_notice_is_pathless_scoped_and_owner_only(string formerExtractor)
    {
        using var index = new KnowledgeIndex(Database);
        _ = index.Stats("presentation");
        RecordFile("presentation", formerExtractor);
        RecordFile("neighbor", "plain-text");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await using WebApplication app = builder.Build();
        app.Use(async (context, next) =>
        {
            var fixtureRole = context.Request.Headers["X-Fixture-Role"].ToString();
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            if (fixtureRole.Length > 0) context.Items["PaRuXOwner"] = fixtureRole;
            await next(context);
        });
        app.MapGet("/api/v1/knowledge/sources/{id}/status",
            (string id, Microsoft.AspNetCore.Http.HttpContext context) =>
                KnowledgeSourceStatusResponse.Create(context, id, index, job: null));
        await app.StartAsync();

        using var client = app.GetTestClient();
        foreach (var (scope, role, include) in new[]
        {
            ("presentation", "desktop", true),
            ("presentation", "paired", false),
            ("presentation", "", false),
            ("neighbor", "desktop", false)
        })
        {
            using var request = Request(scope, role);
            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(include, json.RootElement.TryGetProperty("presentationCacheGuidance", out var guidance));
            Assert.False(json.RootElement.TryGetProperty("archiveCacheGuidance", out _));
            if (include)
            {
                Assert.True(response.Headers.CacheControl?.NoStore);
                Assert.Equal("presentation_rescan_required", guidance.GetProperty("code").GetString());
                Assert.Single(guidance.EnumerateObject());
            }
            else Assert.Equal(new[] { "chunks", "files", "job", "problems" },
                json.RootElement.EnumerateObject().Select(field => field.Name).OrderBy(name => name));
        }
        Assert.Equal(formerExtractor, ExtractorAt("presentation"));
    }

    [Fact]
    public void Production_get_client_and_localized_row_are_wired_without_a_rescan_call_in_the_get()
    {
        string root = RepoRoot();
        string server = File.ReadAllText(Path.Combine(root, "src/PaRuX.Server/Knowledge/KnowledgeService.cs"));
        int start = server.IndexOf("app.MapGet(\"/api/v1/knowledge/sources/{id}/status\"", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string route = server[start..server.IndexOf("static IResult IndexBusy", start, StringComparison.Ordinal)];
        Assert.Contains("KnowledgeSourceStatusResponse.Create(http, id, svc.Index, svc.Status(id))", route, StringComparison.Ordinal);
        Assert.DoesNotContain("svc.Start", route, StringComparison.Ordinal);

        string client = File.ReadAllText(Path.Combine(root, "src/PaRuX.App/Services/KnowledgeClient.cs"));
        Assert.Contains("NullableStr(guidance, \"code\") == \"archive_rescan_required\"", client, StringComparison.Ordinal);
        string view = File.ReadAllText(Path.Combine(root, "src/PaRuX.App/Views/SettingsView.Knowledge.cs"));
        Assert.Contains("st.ArchiveCacheGuidance == KnowledgeArchiveCacheGuidance.RescanRequired", view, StringComparison.Ordinal);
        Assert.Contains("Some archive results are hidden until you rescan this source.", view, StringComparison.Ordinal);
        Assert.Contains("Alcuni risultati degli archivi restano nascosti", view, StringComparison.Ordinal);
    }

    private static HttpRequestMessage Request(string id, string role)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/knowledge/sources/" + id + "/status");
        if (role.Length > 0) request.Headers.Add("X-Fixture-Role", role);
        return request;
    }

    private void RecordFile(string source, string extractor)
    {
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = @"INSERT INTO kn_files(source_id,path,name,size,mtime_ticks,hash,tier,extractor,indexed_utc)
VALUES($source,'fixture-private.zip','fixture-private.zip',1,1,'fixture','Structured',$kind,'2026-01-01')
ON CONFLICT(source_id,path) DO UPDATE SET extractor=excluded.extractor;";
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$kind", extractor);
        command.ExecuteNonQuery();
    }

    private void SetFormerExtractor(string source, string extractor)
    {
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "UPDATE kn_files SET extractor=$kind WHERE source_id=$source;";
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$kind", extractor);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private string? ExtractorAt(string source)
    {
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT extractor FROM kn_files WHERE source_id=$source;";
        command.Parameters.AddWithValue("$source", source);
        return command.ExecuteScalar() as string;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static string RepoRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        return Assert.IsType<DirectoryInfo>(root).FullName;
    }

    public void Dispose()
    {
        if (Directory.Exists(_work)) Directory.Delete(_work, recursive: true);
    }
}
