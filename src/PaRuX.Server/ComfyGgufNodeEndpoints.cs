using System.Text.Json.Nodes;

namespace PaRuX.Server;

/// <summary>Owner-only API for the PaRuX-managed ComfyUI-GGUF node: status, consented install at the pinned commit,
/// verification against the running ComfyUI (/object_info lists every required node), and removal of PaRuX's own copy.</summary>
internal static class ComfyGgufNodeEndpoints
{
    internal const string Route = "/api/v1/media/gguf-node";
    internal sealed record InstallRequest(bool? Consent);

    internal static void Map(WebApplication app)
    {
        app.MapGet(Route, (ComfyGgufNodeService gguf) => Results.Ok(gguf.Status())).RequireDesktopOwner();

        app.MapPost(Route + "/install", async (InstallRequest? request, ComfyGgufNodeService gguf, CancellationToken ct) =>
        {
            if (request?.Consent != true)
                return Results.BadRequest(new { error = "Installing the ComfyUI-GGUF node needs explicit consent (consent: true)." });
            ComfyGgufOperationResult result = await gguf.InstallAsync(consent: true, ct);
            return result.Success ? Results.Ok(result) : Results.Json(result, statusCode: StatusCodes.Status409Conflict);
        }).RequireDesktopOwner();

        app.MapPost(Route + "/verify", async (ComfyGgufNodeService gguf, LocalAiProcessManager process, CancellationToken ct) =>
        {
            if (process.GetMediaProcessId() is not int pid)
                return Results.Conflict(new { error = "Start the media engine (ComfyUI) first: verification asks the running ComfyUI which nodes it loaded." });
            // ComfyUI loads custom nodes only at start: a process started before the node was (re)installed still runs the old code.
            string marker = Path.Combine(LocalAiPaths.ComfyApp, "custom_nodes", "ComfyUI-GGUF", ComfyGgufNodeService.MarkerName);
            if (gguf.Status().State == "installed_unverified" && File.Exists(marker))
            {
                DateTime started;
                try { using var p = System.Diagnostics.Process.GetProcessById(pid); started = p.StartTime.ToUniversalTime(); }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { started = DateTime.MinValue; }
                if (started < File.GetLastWriteTimeUtc(marker))
                    return Results.Conflict(new { error = "The media engine was started before the GGUF node was installed. Restart the media engine, then verify." });
            }
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            ComfyGgufOperationResult result = await gguf.VerifyAsync(async (node, token) =>
            {
                using HttpResponseMessage r = await http.GetAsync("http://127.0.0.1:8188/object_info/" + Uri.EscapeDataString(node), token);
                if (!r.IsSuccessStatusCode) return false;
                return JsonNode.Parse(await r.Content.ReadAsStringAsync(token))?[node] is not null;
            }, ct);
            return result.Success ? Results.Ok(result) : Results.Json(result, statusCode: StatusCodes.Status409Conflict);
        }).RequireDesktopOwner();

        app.MapPost(Route + "/uninstall", async (ComfyGgufNodeService gguf, CancellationToken ct) =>
        {
            ComfyGgufOperationResult result = await gguf.UninstallAsync(ct);
            return result.Success ? Results.Ok(result) : Results.Json(result, statusCode: StatusCodes.Status409Conflict);
        }).RequireDesktopOwner();
    }
}
