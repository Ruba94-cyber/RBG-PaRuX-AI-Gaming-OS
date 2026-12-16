using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>The Corporate Viewer runtime card intentionally has no diagnostic or management fields.</summary>
internal sealed record CorporateViewerRuntimeStatus(IReadOnlyList<CorporateViewerRuntimeBackend> Backends)
{
    public bool BasicStatusOnly => true;

    internal static IResult CreateResult(RuntimeManagerStatus status)
    {
        List<CorporateViewerRuntimeBackend> backends = [];
        foreach (var backend in status.Backends)
        {
            // Only product-defined labels, never an arbitrary string from runtime status.
            string? label = backend.Backend switch
            {
                "text-cpu" => "text-cpu",
                "text-vulkan" => "text-vulkan",
                _ => null
            };
            if (label is not null)
                backends.Add(new(label, backend.Installed, backend.Running, backend.Healthy));
        }

        return Results.Ok(new CorporateViewerRuntimeStatus(backends));
    }
}

internal sealed record CorporateViewerRuntimeBackend(string Backend, bool Installed, bool Running, bool Healthy);
