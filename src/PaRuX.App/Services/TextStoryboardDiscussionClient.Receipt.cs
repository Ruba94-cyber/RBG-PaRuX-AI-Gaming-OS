using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static partial class TextStoryboardDiscussionClient
{
    private const int MaximumResponseBytes = 16 * 1024;
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 6
    };

    internal static async Task<StoryboardDiscussionResponse?> ReadExactReplyAsync(
        HttpResponseMessage response, StoryboardDiscussionRequest input, CancellationToken ct)
    {
        if (response.StatusCode != System.Net.HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/json"
            || response.Content.Headers.ContentLength is > MaximumResponseBytes) return null;
        try
        {
            await using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var bytes = new byte[MaximumResponseBytes + 1];
            int read = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, ct).ConfigureAwait(false);
            if (read is 0 or > MaximumResponseBytes) return null;
            var reply = JsonSerializer.Deserialize<StoryboardDiscussionResponse>(bytes.AsSpan(0, read), Wire);
            ct.ThrowIfCancellationRequested();
            return reply is not null && reply.RequestId == input.RequestId && reply.Identity == input.Identity
                && reply.RequestSha256 == input.RequestSha256()
                && StoryboardDiscussionRequest.ValidLine(reply.Reply, 1600)
                // This is a text-only scene reply, not a new navigable link in Chat.
                && !reply.Reply.Contains("](", StringComparison.Ordinal)
                && ComicStoryResponse.VerifiedDisplaySelection(reply.ModelFile, reply.RuntimeBackend, reply.TextSelection)
                    == ComicStoryResponse.ReviewedResidentStandard
                ? reply : null;
        }
        catch (JsonException) { return null; }
    }
}
