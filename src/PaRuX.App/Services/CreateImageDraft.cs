using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>One observed Create-local selection and its write/observation epoch. Not a Core route or byte pin.</summary>
internal sealed record CreateImagePreference(long Revision, string Lane, string CurrentFile, string Template,
    string? Family, bool IsCheckpointPinned, string? PinnedFile, bool IsOverridden, string RoutingMode, bool RoutingUsesOverride);

/// <summary>One explicitly requested image draft. The review may replace its prompt only.</summary>
internal sealed class CreateImageDraft(long modeVisit, long imageRevision, CreateImagePreference preference,
    string prompt, string? negative, int width, int height, long seed, bool enhance, IEnumerable<MediaLoraSelection>? loras)
{
    private readonly (string Name, double Strength)[]? _loras = loras?.Select(item => (item.Name, item.Strength)).ToArray();
    internal bool Enhance { get; } = enhance;

    internal bool Owns(long activeModeVisit, long activeImageRevision, CreateImagePreference? activePreference) =>
        modeVisit == activeModeVisit && imageRevision == activeImageRevision && preference == activePreference;

    internal void Apply(MediaJobRequest request)
    {
        request.Prompt = prompt;
        request.NegativePrompt = negative;
        request.Width = width;
        request.Height = height;
        request.Seed = seed;
        request.Loras = _loras?.Select(item => new MediaLoraSelection { Name = item.Name, Strength = item.Strength }).ToList();
    }
}
