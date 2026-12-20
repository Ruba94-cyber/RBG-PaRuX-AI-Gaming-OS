using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class CorporateChatRecoveryClient
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false
    };

    internal static async Task<CorporateChatRecoveryReview?> ReviewAsync(WorkflowQueueIdentity core, CancellationToken ct)
    {
        var review = await ReadAsync<CorporateChatRecoveryReview>(core, "/api/v1/models/corporate-chat-recovery/review", null, ct)
            .ConfigureAwait(false);
        return review?.IsDisplayable == true ? review : null;
    }

    internal static async Task<bool> ApplyAsync(WorkflowQueueIdentity core, CorporateChatRecoveryReview review, CancellationToken ct)
    {
        var result = await ReadAsync<CorporateChatRecoveryReceipt>(core, "/api/v1/models/corporate-chat-recovery",
            new ApplyCorporateChatRecoveryRequest(review.ReviewId), ct).ConfigureAwait(false);
        return result is not null && result.ReviewId == review.ReviewId && result.StarterBytes == review.StarterBytes
            && string.Equals(result.StarterName, review.StarterName, StringComparison.Ordinal);
    }

    private static async Task<T?> ReadAsync<T>(WorkflowQueueIdentity core, string route, object? body, CancellationToken ct)
        where T : class
    {
        if (!OwnsCore()) return null;
        bool OwnsCore() => CorporateMode.IsActive && PaRuXServerController.TryReadReviewedCoreIdentity() == core;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        var peer = new PaRuX.Server.ExpectedPeerIdentity(core.ProcessId, core.ProcessStartUtcTicks, core.ImagePath);
        using var http = new HttpClient(PaRuX.Server.AttestedLoopbackHttp.CreateHandler(
            target => target.Address.Equals(IPAddress.Loopback) && target.Port == core.Endpoint.Port && OwnsCore()
                ? [peer] : Array.Empty<PaRuX.Server.ExpectedPeerIdentity>(), allowUnattestedWhenPlatformUnsupported: false));
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(core.Endpoint, route));
        request.Headers.Add("X-PaRuX-Token", core.OwnerToken);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (!OwnsCore()) return null;
        using HttpResponseMessage response = await http.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK || response.Headers.CacheControl?.NoStore != true
            || response.Content.Headers.NonValidated.Contains("Content-Range") || response.Headers.NonValidated.Contains("Content-Range")
            || response.Content.Headers.NonValidated.Contains("Content-Encoding")
            || !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            return null;
        await response.Content.LoadIntoBufferAsync(4 * 1024, budget.Token).ConfigureAwait(false);
        T? result = await response.Content.ReadFromJsonAsync<T>(Wire, budget.Token).ConfigureAwait(false);
        budget.Token.ThrowIfCancellationRequested();
        return OwnsCore() ? result : null;
    }
}
