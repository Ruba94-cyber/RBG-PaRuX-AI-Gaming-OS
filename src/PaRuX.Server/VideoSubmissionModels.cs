using System.Text.Json.Nodes;

namespace PaRuX.Server;

/// <summary>Only attributes managed video output when every submitted clip has the same known loader literals.
/// No file lookup, runtime attestation or recovery inference is implied.</summary>
internal sealed class VideoSubmissionModels
{
    internal sealed record Checkpoints(string Primary, string? Secondary);
    private bool _observed;
    internal Checkpoints? Confirmed { get; private set; }

    internal void Observe(JsonObject request, VideoFamilyContract contract)
    {
        var primary = SubmittedMediaCheckpoint.Read(request, contract.LoaderNode, contract.LoaderInput, contract.LoaderClass, allowGguf: true);
        var secondary = contract.SecondaryCheckpoint is { } target ? SubmittedMediaCheckpoint.Read(request, target.Node, target.Input, "UNETLoader", allowGguf: false) : null;
        Checkpoints? current = primary == null || (contract.SecondaryCheckpoint.HasValue && secondary == null)
            ? null : new(primary, secondary);
        if (!_observed) Confirmed = current;
        else if (current != Confirmed) Confirmed = null;
        _observed = true;
    }
}
