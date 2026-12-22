using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Versioned narrow append mode on the already authorized retained-history endpoint.</summary>
internal static class RetainedConversationWriteEndpoint
{
    internal const string Mode = "retained-text-v1";
    internal const string CapabilityHeader = "X-PaRuX-Retained-History-Write";

    internal static IResult Read(string id, ConversationStore store, HttpContext context)
    {
        if (store.Get(id) is not { } doc)
            return Results.NotFound(new { error = "Conversation not found" });
        Advertise(context);
        return Results.Ok(doc);
    }

    private static void Advertise(HttpContext context)
    {
        // Only observed HTTP responses can establish the Android write contract.
        context.Response.Headers[CapabilityHeader] = Mode;
        context.Response.Headers.CacheControl = "no-store";
    }

    internal static IResult Write(string id, RetainedConversationWriteRequest request,
        ConversationStore store, HttpContext context)
    {
        if (request.Mode is null)
        {
            if (request.ObservedId is not null || request.ExpectedDocumentSha256 is not null
                || request.UserText is not null || request.AssistantText is not null)
                return Results.BadRequest(new { error = "Invalid retained history write mode." });
            try
            {
                ConversationDocument doc = store.Save(id, new ConversationUpsertRequest
                {
                    Title = request.Title ?? string.Empty,
                    CreatedUtc = request.CreatedUtc,
                    UpdatedUtc = request.UpdatedUtc,
                    DocumentJson = request.DocumentJson ?? string.Empty,
                });
                Advertise(context);
                return Results.Ok(doc);
            }
            catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
        }

        if (request.Mode != Mode || !string.Equals(request.ObservedId, id, StringComparison.Ordinal)
            || request.DocumentJson is not null || request.Title is not null
            || request.CreatedUtc != default || request.UpdatedUtc != default
            || request.ExpectedDocumentSha256 is null || request.UserText is null || request.AssistantText is null)
            return Results.BadRequest(new { error = "Invalid retained text append." });

        if (request.ExpectedDocumentSha256.Length != 64 || request.UserText.Length > 32_768
            || request.AssistantText.Length > 32_768)
            return Results.BadRequest(new { error = "Invalid retained text append." });
        context.Response.Headers.CacheControl = "no-store";
        if (context.RequestAborted.IsCancellationRequested)
            return Results.Conflict();

        string? digest = store.AppendRetainedTextTurn(id, request.ExpectedDocumentSha256,
            request.UserText, request.AssistantText, requireDocumentIdentity: true);
        // Keep unavailable, private, ambiguous and stale documents indistinguishable here.
        return digest is null ? Results.Conflict() : Results.Ok(new RetainedConversationAppendReceipt(Mode, id, digest));
    }
}

internal sealed record RetainedConversationAppendReceipt(string Mode, string Id, string DocumentSha256);

internal sealed class RetainedConversationWriteRequest
{
    public string? Title { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public string? DocumentJson { get; set; }

    public string? Mode { get; set; }
    public string? ObservedId { get; set; }
    public string? ExpectedDocumentSha256 { get; set; }
    public string? UserText { get; set; }
    public string? AssistantText { get; set; }
}
