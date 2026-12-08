using Microsoft.Data.Sqlite;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal static class ConversationMediaEndpoints
{
    internal static IResult AcceptJob(HttpContext context, MediaJobRequest request, ConversationStore store, Func<MediaJobStatus> accept)
    {
        if (request.StoryClip != null && !DesktopOwnerRouteExtensions.IsDesktopOwner(context))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        Guid conversation = default, device = default;
        if (request.CreateMediaConversationAnchor && request.ConversationId == null)
            return Results.BadRequest(new { error = "A media history anchor needs a conversation id." });
        if (request.ConversationId != null)
        {
            if (!TryPairedDevice(context, out device))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!Guid.TryParseExact(request.ConversationId, "D", out conversation) || conversation == Guid.Empty)
                return Results.BadRequest(new { error = "A valid saved conversation id is required." });
        }

        MediaJobStatus receipt;
        try { receipt = accept(); }
        catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }

        // A job is already admitted here. Never turn a later history error into a fake admission
        // failure or retry the job. A client can check the existing job in the unchanged queue.
        if (conversation != Guid.Empty)
        {
            receipt.ConversationLink = "unconfirmed";
            if (Guid.TryParseExact(receipt.Id, "N", out Guid job) && job != Guid.Empty)
            {
                try
                {
                    receipt.ConversationLink = store.AddMediaReference(conversation, device, job, request.CreateMediaConversationAnchor) switch
                    {
                        ConversationMediaAttachResult.Attached or ConversationMediaAttachResult.AlreadyAttached => "attached",
                        ConversationMediaAttachResult.ConversationMissing => "conversation_missing",
                        ConversationMediaAttachResult.LimitReached => "limit_reached",
                        _ => "unconfirmed"
                    };
                }
                catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
                {
                    // The receipt does not disclose state directory, document contents or pairing details.
                }
            }
        }
        return Results.Accepted("/api/v1/jobs", receipt);
    }

    public static IResult List(Guid conversationId, HttpContext context, ConversationStore store)
    {
        if (!TryPairedDevice(context, out Guid device)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (conversationId == Guid.Empty) return Results.BadRequest(new { error = "A valid conversation id is required." });
        try
        {
            return Results.Ok(store.ListMediaReferences(conversationId, device)
                .Select(job => job.ToString("N")).ToArray());
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return Results.Problem("Chat media references are temporarily unavailable.", statusCode: 503);
        }
    }

    private static bool TryPairedDevice(HttpContext context, out Guid id)
    {
        const string prefix = "device:";
        id = default;
        return context.Items["PaRuXOwner"] is string principal &&
            principal.StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(principal[prefix.Length..], "N", out id) && id != Guid.Empty;
    }
}
