using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>The bounded task fields used by an explicitly reviewed receipt, never the task's goal or context.</summary>
internal sealed record CommandCenterTaskReceipt(
    string Id, string? Role, string Status, string? VerificationStatus, Guid? ComputerUseRunId, string? ResultJson)
{
    internal const int MaximumResponseBytes = 1024 * 1024;
    internal const int MaximumReceiptCharacters = 32_768;
    internal const string UnavailableMessage = "The reviewed receipt or its local Core is no longer available.";
    private static readonly string[] Fields = ["id", "role", "status", "verificationStatus", "computerUseRunId", "resultJson"];

    public override string ToString() => "Private Command Center receipt scope";

    internal static async Task<CommandCenterTaskReceipt> ReadAsync(HttpResponseMessage response, string expectedTask,
        CancellationToken ct)
    {
        if (response.Headers.NonValidated.Contains("Content-Range")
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
            for (int i = 0; i < Fields.Length; i++)
            {
                if (!property.Name.Equals(Fields[i], StringComparison.OrdinalIgnoreCase)) continue;
                int bit = 1 << i;
                if (!property.NameEquals(Fields[i]) || (seen & bit) != 0) throw Unavailable();
                seen |= bit;
                values[i] = property.Value;
                break;
            }
        }

        string? id = ReadString(values[0], 32);
        string? role = ReadString(values[1], 64);
        string? status = ReadString(values[2], 32);
        string? verdict = ReadString(values[3], 32);
        string? run = ReadString(values[4], 36);
        string? receipt = ReadString(values[5], MaximumReceiptCharacters);
        if (!Guid.TryParseExact(id, "N", out var task) || task == Guid.Empty || task.ToString("N") != id
            || id != expectedTask || status is null || !AgentTaskStatus.All.Contains(status))
            throw Unavailable();
        // An omitted run is the established legacy/missing-attempt form. A
        // real current receipt has a run, and its other selected fields must
        // be present even when the current Core explicitly sends null.
        if (run is null) return new(id!, role, status, verdict, null, null);
        const int Complete = (1 << 6) - 1;
        if (seen != Complete || !Guid.TryParseExact(run, "D", out var attempt) || attempt == Guid.Empty
            || attempt.ToString("D") != run) throw Unavailable();
        return new(id!, role, status, verdict, attempt, receipt);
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
