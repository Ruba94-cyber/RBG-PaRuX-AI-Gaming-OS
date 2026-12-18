using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaDiscoveryPublisherTreeIdentityTests
{
    private static readonly string Digest = new('b', 64);

    private static string FileJson(string fields) =>
        """[{"type":"file","path":"weights.safetensors",""" + fields.Replace("@sha", Digest, StringComparison.Ordinal) + "}]";

    [Theory]
    [InlineData(""" "size":1000,"lfs":{"oid":"@sha","size":1001} """, "conflicting_tree_file")]
    [InlineData(""" "size":1000,"lfs":{"oid":"@sha","size":0} """, "conflicting_tree_file")]
    [InlineData(""" "size":"1000","lfs":{"oid":"@sha","size":1000} """, "conflicting_tree_file")]
    [InlineData(""" "size":1000,"Size":999,"lfs":{"oid":"@sha"} """, "conflicting_tree_file")]
    [InlineData(""" "size":1000,"lfs":{"oid":"@sha","OID":"not-a-pin"} """, "conflicting_tree_file")]
    [InlineData(""" "size":1000,"lfs":{"oid":false,"sha256":"@sha"} """, "conflicting_tree_file")]
    [InlineData(""" "size":1000,"lfs":{"oid":"@sha","sha256":"not-a-pin"} """, "conflicting_tree_file")]
    [InlineData(""" "size":1000,"lfs":{"oid":"@sha","oid":"@sha"} """, "bad_json")]
    [InlineData(""" "size":1000,"path":"other.safetensors","lfs":{"oid":"@sha"} """, "bad_json")]
    [InlineData(""" "size":1000,"lfs":[{"oid":"@sha"}] """, "conflicting_tree_file")]
    public void Ambiguous_tree_evidence_never_yields_a_pin(string fields, string code)
    {
        Assert.Equal(code, Assert.Throws<MediaDiscoveryFetchException>(() =>
            HuggingFaceMediaDiscoveryProvider.ParseTree(FileJson(fields))).Code);
    }

    [Theory]
    [InlineData(""" "size":1000,"lfs":{"oid":"@sha","size":1000,"pointerSize":135} """)]
    [InlineData(""" "size":1000,"lfs":{"sha256":"@sha"} """)]
    [InlineData(""" "size":1000,"lfs":{"oid":"@sha","sha256":null} """)]
    [InlineData(""" "lfs":{"oid":"@sha","sha256":"@sha","size":1000} """)]
    public void Complete_consistent_evidence_pins_the_file(string fields)
    {
        MediaRepoFile file = Assert.Single(HuggingFaceMediaDiscoveryProvider.ParseTree(FileJson(fields)));
        Assert.Equal(1000, file.SizeBytes);
        Assert.Equal(Digest, file.Sha256);
    }

    [Theory]
    [InlineData(""" "size":1000 """)]
    [InlineData(""" "size":1000,"lfs":null """)]
    [InlineData(""" "size":1000,"lfs":{"oid":"not-a-pin","size":1000} """)]
    public void Ordinary_or_unpinned_files_remain_unverified(string fields)
    {
        MediaRepoFile file = Assert.Single(HuggingFaceMediaDiscoveryProvider.ParseTree(FileJson(fields)));
        Assert.Equal(1000, file.SizeBytes);
        Assert.Null(file.Sha256);
    }

    [Fact]
    public async Task Refusing_a_later_page_does_not_publish_an_earlier_pin()
    {
        using var handler = new PagedTreeHandler();
        using var client = new HttpClient(handler);
        var provider = new HuggingFaceMediaDiscoveryProvider(client, "https://huggingface.co");
        var error = await Assert.ThrowsAsync<MediaDiscoveryFetchException>(() =>
            provider.ListFilesAsync("fixture/video", new string('a', 40), default));
        Assert.Equal("conflicting_tree_file", error.Code);
        Assert.Equal(2, handler.Requests);
    }

    [Theory]
    [InlineData("weights.safetensors")]
    [InlineData("video.gguf")]
    [InlineData("onnx/model.onnx")]
    public async Task Ancillary_document_metadata_does_not_hide_an_exact_checkpoint(string path)
    {
        const string ancillary = """{"type":"file","path":"README.md","size":10,"Lfs":[],"lfs":{"size":9}}""";
        using var handler = new AncillaryTreeHandler(path, ancillary);
        using var client = new HttpClient(handler);
        var provider = new HuggingFaceMediaDiscoveryProvider(client, "https://huggingface.co");
        var files = await provider.ListFilesAsync("fixture/video", new string('a', 40), default);
        var file = Assert.Single(files, f => f.Path == path);
        Assert.Equal(1000, file.SizeBytes);
        Assert.Equal(Digest, file.Sha256);
        Assert.Null(Assert.Single(files, f => f.Path == "README.md").Sha256);
        Assert.Equal(2, handler.Requests);
    }

    [Theory]
    [InlineData("video.GGUF")]
    [InlineData("onnx/model.onnx")]
    public void Alternate_discovery_model_formats_keep_strict_pin_validation(string path)
    {
        string json = FileJson(""" "size":1000,"lfs":{"oid":"@sha","size":1001} """)
            .Replace("weights.safetensors", path, StringComparison.Ordinal);
        Assert.Equal("conflicting_tree_file", Assert.Throws<MediaDiscoveryFetchException>(() =>
            HuggingFaceMediaDiscoveryProvider.ParseTree(json)).Code);
    }

    [Fact]
    public void Ancillary_classification_requires_unambiguous_path_and_type()
    {
        const string json = """[{"type":"file","path":"README.md","Path":"video.safetensors","lfs":[]}]""";
        Assert.Equal("conflicting_tree_file", Assert.Throws<MediaDiscoveryFetchException>(() =>
            HuggingFaceMediaDiscoveryProvider.ParseTree(json)).Code);
    }

    private sealed class AncillaryTreeHandler(string path, string ancillary) : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            string body = Requests == 1
                ? FileJson(""" "size":1000,"lfs":{"oid":"@sha","size":1000} """)
                    .Replace("weights.safetensors", path, StringComparison.Ordinal)
                    .Replace("}]", """},{"type":"file","path":"README.md","size":20}]""", StringComparison.Ordinal)
                : "[" + ancillary + "]";
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) };
            if (Requests == 1)
                response.Headers.TryAddWithoutValidation("Link", "<" + request.RequestUri!.AbsolutePath
                    + "?recursive=true&cursor=next>; rel=\"next\"");
            return Task.FromResult(response);
        }
    }

    private sealed class PagedTreeHandler : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            string fields = Requests == 1
                ? """ "size":1000,"lfs":{"oid":"@sha","size":1000} """
                : """ "size":1000,"lfs":{"oid":"@sha","size":1001} """;
            string body = FileJson(fields);
            if (Requests == 2) body = body.Replace("weights.safetensors", "second.safetensors", StringComparison.Ordinal);
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) };
            if (Requests == 1)
                response.Headers.TryAddWithoutValidation("Link", "<" + request.RequestUri!.AbsolutePath
                    + "?recursive=true&cursor=next>; rel=\"next\"");
            return Task.FromResult(response);
        }
    }
}
