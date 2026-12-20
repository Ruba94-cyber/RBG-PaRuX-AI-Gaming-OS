using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>A passive status read only. The return watcher remains the owner of the launch epoch and close decision.</summary>
internal static class PlayniteReturnObservation
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(8);

    internal static async Task<PlayniteStatusDto?> ReadAsync(
        Func<CancellationToken, Task<ServerBootstrap?>> readAlreadyRunning,
        HttpClient client, CancellationToken ct)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attempt.CancelAfter(ReadBudget);
        CancellationToken readToken = attempt.Token;
        try
        {
            readToken.ThrowIfCancellationRequested();
            ServerBootstrap? core = await readAlreadyRunning(readToken).ConfigureAwait(false);
            readToken.ThrowIfCancellationRequested();
            if (core is null) return null;
            using var request = new HttpRequestMessage(HttpMethod.Get,
                core.Endpoint.TrimEnd('/') + "/api/v1/gaming/playnite/status?live=true");
            request.Headers.Add("X-PaRuX-Token", core.Token);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, readToken)
                .ConfigureAwait(false);
            readToken.ThrowIfCancellationRequested();
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.NonValidated.Contains("Content-Range"))
                return null;
            await response.Content.LoadIntoBufferAsync(128 * 1024, readToken).ConfigureAwait(false);
            var result = await response.Content.ReadFromJsonAsync<PlayniteStatusDto>(Wire, readToken).ConfigureAwait(false);
            readToken.ThrowIfCancellationRequested();
            return result is { Component: not null, Session: not null, Settings: not null } ? result : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null; // An idle read timeout cannot confirm that any process exited.
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }
}
