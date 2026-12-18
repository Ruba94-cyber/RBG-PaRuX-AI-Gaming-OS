using System.Net;
using System.Security.Cryptography;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VerifiedDownloadWholeResponseTests
{
    [Theory]
    [InlineData(202, false)]
    [InlineData(206, false)]
    [InlineData(200, true)]
    public async Task Nonwhole_responses_never_open_the_pinned_artifact_body(int status, bool range)
    {
        byte[] bytes = "synthetic managed artifact"u8.ToArray();
        using var stream = new ObservedStream(bytes);
        using var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StreamContent(stream)
        };
        response.Content.Headers.ContentLength = bytes.Length;
        if (range)
            response.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-24/25");
        using var http = new HttpClient(new InertHandler(response));
        string directory = Path.Combine(Path.GetTempPath(), "parux-fixture-" + Guid.NewGuid().ToString("N"));
        try
        {
            string target = Path.Combine(directory, "fixture.zip");
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => VerifiedDownload.DownloadAsync(
                http, "https://example.invalid/fixture.zip", target, Convert.ToHexString(SHA256.HashData(bytes)),
                bytes.Length, CancellationToken.None));
            Assert.Contains("whole HTTP 200", error.Message);
            Assert.Equal(0, stream.Reads);
            Assert.Empty(Directory.GetFiles(directory));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class InertHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(response);
    }

    private sealed class ObservedStream(byte[] data) : MemoryStream(data)
    {
        internal int Reads { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
