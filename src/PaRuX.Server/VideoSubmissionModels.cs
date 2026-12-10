using System.Text.Json.Nodes;

namespace PaRuX.Server;

/// <summary>Only attributes managed video output when every submitted clip has the same known loader literals.
/// Compares submitted literals, without file lookup or runtime attestation.</summary>
internal sealed class VideoSubmissionModels
{
    internal sealed record Checkpoints(string Primary, string? Secondary);
    private bool _observed;
    internal Checkpoints? Confirmed { get; private set; }

    internal void Observe(JsonObject request, VideoFamilyContract contract)
    {
        Checkpoints? current = Read(request, contract);
        if (!_observed) Confirmed = current;
        else if (current != Confirmed) Confirmed = null;
        _observed = true;
    }

    internal static Checkpoints? Read(JsonObject request, VideoFamilyContract contract)
    {
        var primary = SubmittedMediaCheckpoint.Read(request, contract.LoaderNode, contract.LoaderInput, contract.LoaderClass, allowGguf: true);
        var secondary = contract.SecondaryCheckpoint is { } target ? SubmittedMediaCheckpoint.Read(request, target.Node, target.Input, "UNETLoader", allowGguf: false) : null;
        return primary == null || (contract.SecondaryCheckpoint.HasValue && secondary == null)
            ? null : new(primary, secondary);
    }

    internal static Checkpoints RequireContinuationReceipt(Checkpoints? saved, VideoFamilyContract contract)
    {
        if (saved is null || SubmittedMediaCheckpoint.ValidName(saved.Primary) is null ||
            (contract.SecondaryCheckpoint.HasValue
                ? saved.Secondary?.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) != true
                    || SubmittedMediaCheckpoint.ValidName(saved.Secondary) is null
                : saved.Secondary is not null))
            throw new VideoContinuationLoaderException(
                "The saved video does not have a usable submitted checkpoint receipt. No new clip was submitted.");
        return saved;
    }

    internal static void RequireSameContinuationLoaders(JsonObject request, VideoFamilyContract contract, Checkpoints saved)
    {
        if (Read(request, contract) != saved)
            throw new VideoContinuationLoaderException(
                "The video checkpoint selection no longer matches the saved submission. No replacement clip was submitted.");
    }
}

internal sealed class VideoContinuationLoaderException(string message) : InvalidOperationException(message) { }

internal sealed class VideoContinuationAlreadySubmittedException()
    : InvalidOperationException("A remaining clip already has a saved submission attempt but no recovered output. No duplicate clip was submitted.")
{ }
