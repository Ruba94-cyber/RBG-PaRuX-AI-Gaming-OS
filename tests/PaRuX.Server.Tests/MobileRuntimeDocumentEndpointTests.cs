using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MobileRuntimeDocumentEndpointTests : IClassFixture<ApiSecurityTests.PaRuXFactory>
{
    private readonly ApiSecurityTests.PaRuXFactory _factory;

    public MobileRuntimeDocumentEndpointTests(ApiSecurityTests.PaRuXFactory factory) => _factory = factory;

    [Theory]
    [InlineData("GET", "/api/v2/mobile/runtime", true)]
    [InlineData("POST", "/api/v2/mobile/runtime/load", true)]
    [InlineData("POST", "/api/v2/mobile/documents", true)]
    [InlineData("POST", "/api/v2/mobile/runtime/unload", true)]
    [InlineData("GET", "/api/v2/mobile/documents/abc123/status", true)]
    [InlineData("GET", "/api/v2/mobile/documents/a/b/status", false)]
    [InlineData("POST", "/api/v2/mobile/documents/abc123/status", false)]
    [InlineData("GET", "/api/v2/mobile/runtime/unload", false)]
    [InlineData("POST", "/api/v2/mobile/runtime", false)]
    [InlineData("GET", "/api/v2/mobile/runtime/load", false)]
    [InlineData("PUT", "/api/v2/mobile/documents", false)]
    [InlineData("DELETE", "/api/v2/mobile/documents", false)]
    [InlineData("POST", "/api/v1/runtime/actions", false)]
    [InlineData("POST", "/api/v1/rag/sources", false)]
    public void Paired_device_policy_allows_only_the_exact_mobile_routes(string method, string path, bool allowed) =>
        Assert.Equal(allowed, PairedDeviceEndpointPolicy.IsAllowed(method, path));

    [Theory]
    [InlineData("GET", "/api/v2/mobile/runtime")]
    [InlineData("POST", "/api/v2/mobile/runtime/load")]
    [InlineData("POST", "/api/v2/mobile/runtime/unload")]
    [InlineData("GET", "/api/v2/mobile/documents/abc123/status")]
    [InlineData("POST", "/api/v2/mobile/documents")]
    public async Task Routes_refuse_requests_without_a_token(string method, string path)
    {
        using HttpClient client = _factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") request.Content = JsonContent.Create(new { });
        using HttpResponseMessage response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Authorized_uploads_of_same_name_publish_distinct_complete_files_in_exact_inbox()
    {
        // Safety of the fixture: the module has isolated the data root from any real profile.
        string root = Path.GetFullPath(PaRuXDataRoot.Path);
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), root, StringComparison.OrdinalIgnoreCase);
        PaRuX.Server.Knowledge.LocalFileProtection.RestrictToCurrentUser(root);
        string inbox = Path.Combine(root, MobileRuntimeDocumentEndpoints.InboxFolderName);
        if (Directory.Exists(inbox)) PaRuX.Server.Knowledge.LocalFileProtection.RestrictToCurrentUser(inbox);
        string fileName = "mobile-fixture-" + Guid.NewGuid().ToString("N") + ".txt";
        byte[] first = Encoding.UTF8.GetBytes("Inert first document for a temporary fixture.");
        byte[] second = Encoding.UTF8.GetBytes("Inert second document for a temporary fixture.");
        const string path = "/api/v2/mobile/documents";
        using HttpClient client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-PaRuX-Token", _factory.Services.GetRequiredService<ServerState>().Token);
        var uploads = await Task.WhenAll(client.PostAsJsonAsync(path, Upload(fileName, first)),
            client.PostAsJsonAsync(path, Upload(fileName, second)));
        try
        {
            string? folderSource = null;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < uploads.Length; i++)
            {
                using var response = uploads[i];
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var payload = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
                string name = payload.RootElement.GetProperty("fileName").GetString()!;
                string sourceId = payload.RootElement.GetProperty("sourceId").GetString()!;
                Assert.True(names.Add(name));
                Assert.True(name == fileName || name == Path.GetFileNameWithoutExtension(fileName) + " (2).txt");
                Assert.DoesNotContain(root, payload.RootElement.GetRawText(), StringComparison.Ordinal);
                Assert.False(string.IsNullOrWhiteSpace(sourceId));
                folderSource ??= sourceId;
                Assert.Equal(folderSource, sourceId);
                Assert.Equal(i == 0 ? first : second, await File.ReadAllBytesAsync(
                    Path.Combine(root, MobileRuntimeDocumentEndpoints.InboxFolderName, name)));
            }
            using var known = await client.GetAsync(path + "/" + folderSource + "/status");
            Assert.Equal(HttpStatusCode.OK, known.StatusCode);
            using var unknown = await client.GetAsync(path + "/" + Guid.NewGuid().ToString("N") + "/status");
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            if (OperatingSystem.IsLinux())
            {
                string unrelated = Directory.CreateDirectory(Path.Combine(root, "PHONE-DOCUMENTS")).FullName;
                var misleading = _factory.Services.GetRequiredService<RagStore>().AddSource(unrelated);
                using var wrongFolder = await client.GetAsync(path + "/" + misleading.Id + "/status");
                Assert.Equal(HttpStatusCode.NotFound, wrongFolder.StatusCode);
            }
        }
        finally
        {
            foreach (var upload in uploads) upload.Dispose();
        }
    }

    [Fact]
    public void Inbox_folder_identity_does_not_grant_a_relative_or_different_local_path()
    {
        string root = Path.Combine(Path.GetTempPath(), "parux-mobile-path-test");
        string inbox = Path.Combine(root, "phone-documents");
        Assert.True(MobileRuntimeDocumentEndpoints.IsExactInboxFolder(inbox, Path.Combine(root, ".", "phone-documents") +
            Path.DirectorySeparatorChar));
        Assert.False(MobileRuntimeDocumentEndpoints.IsExactInboxFolder(inbox, "phone-documents"));
        Assert.False(MobileRuntimeDocumentEndpoints.IsExactInboxFolder(inbox, Path.Combine(root, "other-documents")));
        Assert.Equal(OperatingSystem.IsWindows(),
            MobileRuntimeDocumentEndpoints.IsExactInboxFolder(inbox, Path.Combine(root, "PHONE-DOCUMENTS")));
    }

    [Fact]
    public void Runtime_projection_exposes_the_model_file_name_but_never_a_path()
    {
        var status = new RuntimeManagerStatus
        {
            ActiveRole = "standard",
            ActiveModelPath = @"D:\store\models\Qwen3-8B-Q4_K_M.gguf",
            ActiveHasVisionSupport = true,
            VramTotalMib = 16000,
            Backends = { new RuntimeBackendStatus { Backend = "text-cuda", Running = true, Healthy = true, ProcessId = 42 } }
        };

        var projected = MobileRuntimeDocumentEndpoints.ProjectRuntime(status);
        string json = System.Text.Json.JsonSerializer.Serialize(projected);

        Assert.True(projected.TextLoaded);
        Assert.Equal("Qwen3-8B-Q4_K_M.gguf", projected.ActiveModelName);
        Assert.DoesNotContain("store", json);
        Assert.DoesNotContain("42", json.Replace("16000", ""));
    }

    [Fact]
    public void Runtime_projection_reports_not_loaded_when_no_text_backend_is_healthy()
    {
        var status = new RuntimeManagerStatus
        {
            Backends = { new RuntimeBackendStatus { Backend = "text-cuda", Running = true, Healthy = false },
                         new RuntimeBackendStatus { Backend = "media-comfyui", Running = true, Healthy = true } }
        };
        var projected = MobileRuntimeDocumentEndpoints.ProjectRuntime(status);
        Assert.False(projected.TextLoaded);
        Assert.Null(projected.ActiveModelName);
    }

    [Fact]
    public void Index_status_projection_keeps_counts_and_a_bare_file_name_only()
    {
        var progress = new PaRuX.Server.Knowledge.IndexProgress("running", 3, 2, 0, 0, 1, 0, 0, 0, 0, @"D:\store\inbox\Report.pdf")
        { CurrentPage = 4, TotalPages = 20 };
        var job = new PaRuX.Server.Knowledge.KnowledgeJobStatus("src", "running", progress, null, DateTime.UtcNow);

        var projected = MobileRuntimeDocumentEndpoints.ProjectIndexStatus(job, 2, 17);
        string json = System.Text.Json.JsonSerializer.Serialize(projected);

        Assert.Equal("running", projected.State);
        Assert.Equal("Report.pdf", projected.CurrentFile);
        Assert.Equal(4, projected.CurrentPage);
        Assert.Equal(17, projected.Chunks);
        Assert.DoesNotContain("store", json);
    }

    [Fact]
    public void Index_status_projection_hides_exception_text_and_defaults_to_idle()
    {
        var failed = new PaRuX.Server.Knowledge.KnowledgeJobStatus("src", "failed", null, "IOException at D:\\secret", DateTime.UtcNow);
        var projected = MobileRuntimeDocumentEndpoints.ProjectIndexStatus(failed, 0, 0);
        Assert.Equal("index_failed", projected.Error);
        Assert.DoesNotContain("secret", System.Text.Json.JsonSerializer.Serialize(projected));
        Assert.Equal("idle", MobileRuntimeDocumentEndpoints.ProjectIndexStatus(null, 0, 0).State);
    }

    private static MobileRuntimeDocumentEndpoints.MobileDocumentUploadRequest Upload(string name, byte[] data) =>
        new() { FileName = name, ContentBase64 = Convert.ToBase64String(data) };

    [Theory]
    [InlineData("notes.txt", "notes.txt")]
    [InlineData("Report.PDF", "Report.PDF")]
    [InlineData(@"..\..\Windows\evil.md", "evil.md")]
    [InlineData("/etc/passwd.txt", "passwd.txt")]
    [InlineData(".hidden.txt", "hidden.txt")]
    public void Upload_validation_accepts_allowed_types_and_strips_any_directory(string input, string expected)
    {
        Assert.True(MobileRuntimeDocumentEndpoints.TryValidateUpload(Upload(input, new byte[] { 1, 2, 3 }), out string name, out byte[] bytes, out _));
        Assert.Equal(expected, name);
        Assert.Equal(3, bytes.Length);
    }

    [Theory]
    [InlineData("tool.exe")]
    [InlineData("script.ps1")]
    [InlineData("noextension")]
    [InlineData("archive.zip")]
    [InlineData("")]
    public void Upload_validation_rejects_executable_and_unknown_types(string input) =>
        Assert.False(MobileRuntimeDocumentEndpoints.TryValidateUpload(Upload(input, new byte[] { 1 }), out _, out _, out _));

    [Fact]
    public void Upload_validation_rejects_empty_oversized_and_malformed_content()
    {
        Assert.False(MobileRuntimeDocumentEndpoints.TryValidateUpload(Upload("a.txt", Array.Empty<byte>()), out _, out _, out _));
        Assert.False(MobileRuntimeDocumentEndpoints.TryValidateUpload(
            Upload("a.txt", new byte[MobileRuntimeDocumentEndpoints.MaxDocumentBytes + 1]), out _, out _, out _));
        Assert.False(MobileRuntimeDocumentEndpoints.TryValidateUpload(
            new() { FileName = "a.txt", ContentBase64 = "not base64 !!" }, out _, out _, out _));
        Assert.False(MobileRuntimeDocumentEndpoints.TryValidateUpload(null, out _, out _, out _));
    }
}
