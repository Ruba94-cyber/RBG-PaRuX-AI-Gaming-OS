using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Server;

namespace PaRuX.Services;

internal static class TrainingPdfPagesClient
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false
    };

    internal static async Task<TrainingPdfPagesRecipePreview?> SendAsync(WorkflowQueueIdentity core,
        TrainingPdfPagesRecipeRequest input, CancellationToken ct)
    {
        // This narrow reviewed route never starts or re-discovers Core.
        if (PaRuXServerController.TryReadReviewedCoreIdentity() != core) return null;
        var peer = new ExpectedPeerIdentity(core.ProcessId, core.ProcessStartUtcTicks, core.ImagePath);
        using var http = new HttpClient(AttestedLoopbackHttp.CreateHandler(
            endpoint => endpoint.Port == core.Endpoint.Port && PaRuXServerController.TryReadReviewedCoreIdentity() == core
                ? new[] { peer } : Array.Empty<ExpectedPeerIdentity>(),
            allowUnattestedWhenPlatformUnsupported: false))
        {
            Timeout = TimeSpan.FromSeconds(60), MaxResponseContentBufferSize = 64 * 1024
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(core.Endpoint, TrainingPdfPagesRecipeRequest.Route))
        {
            Content = JsonContent.Create(input)
        };
        request.Headers.Add("X-PaRuX-Token", core.OwnerToken);
        using HttpResponseMessage response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || PaRuXServerController.TryReadReviewedCoreIdentity() != core) return null;
        var result = await response.Content.ReadFromJsonAsync<TrainingPdfPagesRecipePreview>(Wire, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return PaRuXServerController.TryReadReviewedCoreIdentity() == core && Matches(input, result, Path.Combine(AppPaths.PaRuXRoot, "datasets", "training-recipes")) ? result : null;
    }

    internal static bool Matches(TrainingPdfPagesRecipeRequest input, TrainingPdfPagesRecipePreview? result, string managedRoot)
    {
        if (result?.Recipe is not { SourceFormat: "pdf", Method: TrainingMethod.ContinuedPretraining, Truncated: false } recipe
            || result.FirstPage != input.FirstPage || result.LastPage != input.LastPage || result.DocumentPageCount < result.LastPage
            || recipe.ExtractedCharacters is < 200 or > 1_000_000 || recipe.Rows is < 1 or > 20_000
            || !Digest(result.SelectionSha256) || !Digest(recipe.PreviewSha256)
            || recipe.Preview is not { Count: >= 1 and <= 5 }
            || recipe.Preview.Count != Math.Min(recipe.Rows, 5)
            || recipe.Preview.Any(row => row is not { Length: > 0 and <= 403 }))
            return false;
        if (input.PreviewOnly) return recipe.TrainJsonlPath is null && recipe.Sha256 is null;

        return result.SelectionSha256 == input.ExpectedSelectionSha256 && recipe.PreviewSha256 == input.ExpectedPreviewSha256
            && recipe.Sha256 == input.ExpectedPreviewSha256 && recipe.TrainJsonlPath is { Length: > 0 and <= 1024 } path
            && ConfirmManagedPath(path, managedRoot);

        static bool ConfirmManagedPath(string path, string root)
        {
            const string tail = ".continued-pretraining.jsonl";
            if (!Path.IsPathFullyQualified(path) || !string.Equals(Path.GetFullPath(path), path, StringComparison.Ordinal)
                || !string.Equals(Path.GetDirectoryName(path), Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase))
                return false;
            string name = Path.GetFileName(path);
            return name.Length == 32 + tail.Length && name.EndsWith(tail, StringComparison.Ordinal)
                && Guid.TryParseExact(name[..32], "N", out Guid parsed) && parsed != Guid.Empty
                && parsed.ToString("N") == name[..32];
        }

        static bool Digest(string? value) => value is { Length: 64 } && value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');
    }
}
