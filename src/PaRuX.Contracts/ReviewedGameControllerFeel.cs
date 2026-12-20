using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReviewedGameControllerFeel(string GameId, string GameName, string Review, GamingControllerProfile? Override)
{
    internal static string PathFor(string gameId) => "/api/v1/gaming/library/" + Uri.EscapeDataString(gameId) + "/controller-feel";
    internal bool IsDisplayable(string exactGame) =>
        ValidGameName(GameName) && GameId == exactGame && ManualGameHdrPreferencePolicy.ValidManualGameKey(GameId)
        && Guid.TryParseExact(Review, "N", out Guid value) && value != Guid.Empty
        && (Override is null || Override.Validate() is null);

    internal static bool ValidGameName(string? value) => value is { Length: > 0 and <= 200 }
        && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReviewedGameControllerFeelEdit(string Review, string Action, GameControllerFeelDelta? Values)
{
    internal const string Save = "save";
    internal const string Remove = "remove";
    internal bool IsValid() => Guid.TryParseExact(Review, "N", out Guid value) && value != Guid.Empty
        && (Action == Save && Values is not null || Action == Remove && Values is null);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GameControllerFeelDelta(int LeftDeadzone, int RightDeadzone, int TriggerThreshold,
    bool InvertLeftY, bool InvertRightY, bool? SwapAb)
{
    private const ushort A = 0x1000, B = 0x2000;

    // A/B is offered only for the ordinary checkbox representation.
    // Other remaps remain exactly as saved, never flattened to editor controls.
    internal static bool? ReadSimpleSwap(GamingControllerProfile profile)
    {
        var relevant = profile.ButtonRemap.Where(pair => pair.Key is A or B || pair.Value is A or B).ToArray();
        if (relevant.Length == 0) return false;
        return relevant.Length == 2 && profile.ButtonRemap.GetValueOrDefault(A) == B
            && profile.ButtonRemap.GetValueOrDefault(B) == A ? true : null;
    }

    internal GamingControllerProfile? ApplyTo(GamingControllerProfile? previous)
    {
        if (previous?.Validate() is not null) return null;
        var source = previous ?? new GamingControllerProfile();
        var remap = new Dictionary<ushort, ushort>(source.ButtonRemap);
        if (SwapAb is bool desired)
        {
            if (ReadSimpleSwap(source) is null) return null;
            remap.Remove(A);
            remap.Remove(B);
            if (desired) { remap[A] = B; remap[B] = A; }
        }
        var result = source with
        {
            LeftDeadzone = LeftDeadzone,
            RightDeadzone = RightDeadzone,
            TriggerThreshold = TriggerThreshold,
            InvertLeftY = InvertLeftY,
            InvertRightY = InvertRightY,
            ButtonRemap = remap
        };
        return result.Validate() is null ? result : null;
    }

    internal static bool Same(GamingControllerProfile? left, GamingControllerProfile? right) =>
        left is null ? right is null : right is not null
        && left.LeftDeadzone == right.LeftDeadzone && left.RightDeadzone == right.RightDeadzone
        && left.TriggerThreshold == right.TriggerThreshold && left.InvertLeftY == right.InvertLeftY
        && left.InvertRightY == right.InvertRightY && left.ButtonRemap.Count == right.ButtonRemap.Count
        && left.ButtonRemap.All(pair => right.ButtonRemap.TryGetValue(pair.Key, out ushort mapped) && mapped == pair.Value);
}
