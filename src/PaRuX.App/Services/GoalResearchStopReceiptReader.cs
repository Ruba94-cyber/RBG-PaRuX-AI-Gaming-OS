using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class GoalResearchStopReceiptReader
{
    internal const int MaximumResponseBytes = 1024;

    internal static async Task<StopGoalResearchRunReceipt> ReadAsync(
        HttpResponseMessage response, Guid expectedRun, CancellationToken ct)
    {
        static InvalidDataException Unconfirmed() => new("Core did not confirm Stop for the reviewed run.");
        ct.ThrowIfCancellationRequested();
        if (expectedRun == Guid.Empty || response.StatusCode != HttpStatusCode.Accepted
            || !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)
            || response.Content.Headers.NonValidated.Contains("Content-Range")
            || response.Headers.NonValidated.Contains("Content-Range")
            || response.Content.Headers.ContentLength is <= 0 or > MaximumResponseBytes) throw Unconfirmed();

        using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[MaximumResponseBytes + 1];
        int length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (length is 0 or > MaximumResponseBytes || response.Content.Headers.ContentLength is long declared && declared != length)
            throw Unconfirmed();
        using var document = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 3 });
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw Unconfirmed();

        bool runSeen = false, statusSeen = false;
        foreach (var member in document.RootElement.EnumerateObject())
        {
            if (member.Value.ValueKind != JsonValueKind.String) throw Unconfirmed();
            if (member.NameEquals("runId") && !runSeen && member.Value.GetString() == expectedRun.ToString("D"))
                runSeen = true;
            else if (member.NameEquals("status") && !statusSeen && member.Value.ValueEquals("requested"))
                statusSeen = true;
            else throw Unconfirmed();
        }
        if (!runSeen || !statusSeen) throw Unconfirmed();
        ct.ThrowIfCancellationRequested();
        return new(expectedRun, "requested");
    }
}
