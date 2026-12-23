using System.IO;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace PaRuX.Server;

/// <summary>
/// Ollama's model management routes. Only the desktop owner may call them, and they never do more than the
/// PaRuX UI allows: delete goes through <see cref="ManagedModelDeletionService"/> with all its blockers, and
/// pull, copy and create start no download and write no model. A download needs the Model Hub review, and
/// PaRuX model names are role aliases, so those requests are refused instead of reporting a fake success.
/// </summary>
internal static class OllamaModelManagementEndpoints
{
    internal const int MaximumBodyBytes = 1024 * 1024;

    internal static void MapOllamaModelManagementEndpoints(this WebApplication app)
    {
        app.MapPost("/api/pull", async (HttpContext context, LocalApiServerService localApi,
            ModelDownloadService models, CancellationToken ct) =>
        {
            if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return OwnerRequired();
            string? body = await ReadSmallBodyAsync(context.Request, ct);
            return body == null ? BodyTooLarge() : HandlePull(body,
                name => localApi.ListCatalogModels().Any(model => SameName(model.id, name)
                        && model.ModelPath != null && File.Exists(model.ModelPath))
                    || models.ListManagedLibrary().Any(model => SameName(model.FileName, name)));
        }).WithMetadata(Gateway.DesktopOwnerOnlyMarker.Instance);

        app.MapDelete("/api/delete", async (HttpContext context, LocalApiServerService localApi,
            ManagedModelDeletionService deletion, CancellationToken ct) =>
        {
            if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return OwnerRequired();
            string? body = await ReadSmallBodyAsync(context.Request, ct);
            return body == null ? BodyTooLarge() : await HandleDeleteAsync(body,
                name => localApi.ListCatalogModels().Any(model => SameName(model.id, name)),
                deletion.DeleteAsync, ct);
        }).WithMetadata(Gateway.DesktopOwnerOnlyMarker.Instance);

        app.MapPost("/api/copy", (HttpContext context) => !DesktopOwnerRouteExtensions.IsDesktopOwner(context)
                ? OwnerRequired()
                : Error(StatusCodes.Status501NotImplemented,
                    "PaRuX does not copy models: its model names are fixed role aliases. Assign models to roles in PaRuX."))
            .WithMetadata(Gateway.DesktopOwnerOnlyMarker.Instance);

        app.MapPost("/api/create", (HttpContext context) => !DesktopOwnerRouteExtensions.IsDesktopOwner(context)
                ? OwnerRequired()
                : Error(StatusCodes.Status501NotImplemented,
                    "PaRuX does not build models from Ollama Modelfiles. Import a GGUF or create a profile in PaRuX."))
            .WithMetadata(Gateway.DesktopOwnerOnlyMarker.Instance);
    }

    internal static IResult HandlePull(string body, Func<string, bool> isInstalled)
    {
        if (!TryReadModel(body, out string name, out bool stream))
            return Error(StatusCodes.Status400BadRequest, "a single non-empty model name is required");
        if (!isInstalled(name))
            return Error(StatusCodes.Status501NotImplemented,
                "model '" + name + "' is not installed. PaRuX does not download models through this API: "
                + "review and download it in the PaRuX Model Hub.");
        // Truthful for a model that is already on this PC: nothing is left to fetch.
        return stream
            ? Results.Text("{\"status\":\"success\"}\n", "application/x-ndjson")
            : Results.Json(new { status = "success" });
    }

    internal static async Task<IResult> HandleDeleteAsync(string body, Func<string, bool> isAlias,
        Func<string?, CancellationToken, Task<ManagedModelDeleteResult>> delete, CancellationToken ct)
    {
        if (!TryReadModel(body, out string name, out _))
            return Error(StatusCodes.Status400BadRequest, "a single non-empty model name is required");
        if (isAlias(name))
            return Error(StatusCodes.Status400BadRequest,
                "'" + name + "' is a PaRuX role alias, not a model file. Name a managed model file.");
        ct.ThrowIfCancellationRequested();
        ManagedModelDeleteResult result = await delete(name, ct).ConfigureAwait(false);
        return result.Status switch
        {
            ManagedModelDeleteStatus.Deleted => Results.Ok(),
            ManagedModelDeleteStatus.NotFound => Error(StatusCodes.Status404NotFound, "model '" + name + "' not found"),
            ManagedModelDeleteStatus.Refused => Error(StatusCodes.Status409Conflict, result.Message),
            _ => Error(StatusCodes.Status400BadRequest, result.Message)
        };
    }

    /// <summary>Reads "model" (or the legacy "name"), dropping Ollama's implicit ":latest" tag.</summary>
    internal static bool TryReadModel(string body, out string name, out bool stream)
    {
        name = string.Empty;
        stream = true;
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            string? selected = null;
            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (property.Name is "model" or "name")
                {
                    // Two selectors, even equal ones, are ambiguous for a destructive request.
                    if (selected != null || property.Value.ValueKind != JsonValueKind.String) return false;
                    selected = property.Value.GetString();
                }
                else if (property.Name == "stream" && property.Value.ValueKind == JsonValueKind.False)
                    stream = false;
            }
            if (selected == null) return false;
            if (selected.EndsWith(":latest", StringComparison.OrdinalIgnoreCase)) selected = selected[..^":latest".Length];
            if (string.IsNullOrWhiteSpace(selected) || selected.Length > 256 || selected.Any(char.IsControl)) return false;
            name = selected;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static bool SameName(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static async Task<string?> ReadSmallBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > MaximumBodyBytes) return null;
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaximumBodyBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static IResult Error(int status, string message) =>
        Results.Json(new { error = message }, statusCode: status);

    private static IResult BodyTooLarge() => Error(StatusCodes.Status413PayloadTooLarge, "request body is too large");

    private static IResult OwnerRequired() =>
        Error(StatusCodes.Status403Forbidden, "model management requires the PaRuX desktop owner");
}
