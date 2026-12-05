using PaRuX.Contracts;
using System.Net;

namespace PaRuX.Server.Workflow;

/// <summary>Reads one exact reviewed page; the production client has automatic redirects disabled.</summary>
internal static class GoalResearchPageTransport
{
    internal const int MaximumExcerptCharacters = 2500;
    internal const int MaximumTitleCharacters = 200;

    internal static async Task<GoalResearchPage> ReadAsync(HttpClient client, Uri approved,
        Func<HttpContent, CancellationToken, Task<string>> readBoundedBody, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Get, approved);
        request.Headers.UserAgent.ParseAdd("PaRuXLocalAI/1.0");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        // The approved-page client does not follow any redirects, including a
        // new path on the same host. Retain the exact source identity.
        if (response.StatusCode is >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest
            || response.RequestMessage?.RequestUri?.AbsoluteUri != approved.AbsoluteUri)
            throw new InvalidOperationException("The selected source redirected; review the final link separately.");
        response.EnsureSuccessStatusCode();

        string? kind = response.Content.Headers.ContentType?.MediaType;
        bool html = string.Equals(kind, "text/html", StringComparison.OrdinalIgnoreCase);
        if (!html && !string.Equals(kind, "text/plain", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("This source did not return plain text or HTML.");
        string body = await readBoundedBody(response.Content, ct).ConfigureAwait(false);
        var article = html ? WebReadability.Extract(body) : new ReadableArticle(string.Empty, body.Trim(), false);
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(article.Text))
            throw new InvalidDataException("The approved page had no readable excerpt.");
        bool truncated = article.Text.Length > MaximumExcerptCharacters;
        int length = Math.Min(article.Text.Length, MaximumExcerptCharacters);
        if (truncated && char.IsHighSurrogate(article.Text[length - 1])) length--;
        int titleLength = Math.Min(article.Title.Length, MaximumTitleCharacters);
        if (titleLength > 0 && char.IsHighSurrogate(article.Title[titleLength - 1])) titleLength--;
        var retrieved = DateTimeOffset.UtcNow;
        var publication = html ? GoalResearchPublicationMetadata.Read(body, retrieved, ct) : null;
        return new GoalResearchPage(approved.AbsoluteUri, article.Title[..titleLength], article.Text[..length], truncated, retrieved, publication);
    }
}
