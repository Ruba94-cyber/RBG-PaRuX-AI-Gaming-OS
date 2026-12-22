using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>The bounded task fields used by an explicitly reviewed receipt, never the task's goal or context.</summary>
internal sealed record CommandCenterTaskReceipt(
    string Id, string? Role, string Status, string? VerificationStatus, Guid ComputerUseRunId, string ResultFingerprint)
{
    internal const int MaximumResponseBytes = 2048;
    internal const string UnavailableMessage = "The reviewed receipt or its local Core is no longer available.";
    private static readonly string[] Fields = ["id", "role", "status", "verificationStatus", "computerUseRunId", "resultFingerprint"];

    public override string ToString() => "Private Command Center receipt scope";

    internal static async Task<CommandCenterTaskReceipt> ReadAsync(HttpResponseMessage response, string expectedTask,
        CancellationToken ct, bool includePending = false)
    {
        if (response.Headers.CacheControl?.NoStore != true || response.Headers.NonValidated.Contains("Content-Range")
            || response.Content.Headers.NonValidated.Contains("Content-Encoding")) throw Unavailable();
        JsonElement row;
        try
        {
            row = await ReviewedAuditHttpBody.ReadAsync<JsonElement>(response, MaximumResponseBytes, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { throw Unavailable(); }
        ct.ThrowIfCancellationRequested();
        if (row.ValueKind != JsonValueKind.Object) throw Unavailable();

        int seen = 0;
        var values = new JsonElement[Fields.Length];
        foreach (var property in row.EnumerateObject())
        {
            bool recognized = false;
            for (int i = 0; i < Fields.Length; i++)
            {
                if (!property.Name.Equals(Fields[i], StringComparison.OrdinalIgnoreCase)) continue;
                int bit = 1 << i;
                if (!property.NameEquals(Fields[i]) || (seen & bit) != 0) throw Unavailable();
                seen |= bit;
                values[i] = property.Value;
                recognized = true;
                break;
            }
            if (!recognized) throw Unavailable();
        }

        string? id = ReadString(values[0], 32);
        string? role = ReadString(values[1], 64);
        string? status = ReadString(values[2], 32);
        string? verdict = ReadString(values[3], 32);
        // Keep malformed verdict fields distinct from an explicitly empty one.
        if (verdict is null && values[3].ValueKind != JsonValueKind.Null) throw Unavailable();
        string? run = ReadString(values[4], 36);
        string? fingerprint = ReadString(values[5], 64);
        const int Complete = (1 << 6) - 1;
        if (seen != Complete || !Guid.TryParseExact(id, "N", out var task) || task == Guid.Empty || task.ToString("N") != id
            || id != expectedTask || role != "computer-use" || !ComputerUseReceiptObservation.IsReviewableStatus(status, verdict, includePending)
            || !Guid.TryParseExact(run, "D", out var attempt) || attempt == Guid.Empty || attempt.ToString("D") != run
            || !ComputerUseReceiptObservation.IsFingerprint(fingerprint)) throw Unavailable();
        return new(id!, role, status!, verdict, attempt, fingerprint!);
    }

    private static string? ReadString(JsonElement value, int bound)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw Unavailable();
        try { return value.GetString() is { } text && text.Length <= bound ? text : throw Unavailable(); }
        catch (InvalidOperationException) { throw Unavailable(); }
    }

    internal static LocalAiException Unavailable() => new(UnavailableMessage);
}
