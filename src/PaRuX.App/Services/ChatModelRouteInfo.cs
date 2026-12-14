using System.Text.Json;
using System.Text.Json.Nodes;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    /// <summary>Sanitized per-turn routing evidence emitted by PaRuX Core. No filesystem path.</summary>
    public sealed class ChatModelRouteInfo
    {
        // This is a presentation projection of the saved reply, not a Core routing event.
        internal bool IsComicReplyProjection { get; private init; }

        internal string? ComicTextRuntimeBackend { get; private init; }

        internal ComicTextRoleReceipt? ComicTextRoles { get; private init; }

        internal string? ComicTextSelection { get; private init; }

        internal static ChatModelRouteInfo FromComicReply(string? modelFile, bool ownLocalReply, string? backend = null,
            ComicTextRoleReceipt? roles = null, string? selection = null) => new()
        {
            IsComicReplyProjection = true,
            ComicTextRuntimeBackend = ownLocalReply ? ComicStoryResponse.VerifiedDisplayBackend(modelFile, backend) : null,
            ComicTextRoles = ownLocalReply ? ComicStoryResponse.VerifiedDisplayRoles(modelFile, backend, roles, selection) : null,
            ComicTextSelection = ownLocalReply ? ComicStoryResponse.VerifiedDisplaySelection(modelFile, backend, selection, roles) : null,
            SelectedModel = ownLocalReply && ComicStoryResponse.IsDisplayModelFile(modelFile)
                ? modelFile! : string.Empty
        };

        // This is a conservative display check, not an attestation of either
        // source. In particular provider output can carry lookalike control frames.
        internal bool IsUnverifiedReplyRoute { get; private init; }
        private string? AnnouncedRemoteModelId { get; init; }

        internal static ChatModelRouteInfo? UnverifiedSettledReplyRoute(
            ChatModelRouteInfo? preliminary, string? replyLocality, string? replyModel, bool streaming)
        {
            if (streaming || replyLocality != ChatProvenance.RemoteLocality) return null;
            if (!string.IsNullOrWhiteSpace(replyModel)
                && string.Equals(preliminary?.AnnouncedRemoteModelId, replyModel, System.StringComparison.Ordinal)) return null;
            return new() { IsUnverifiedReplyRoute = true };
        }

        public string SelectedModel { get; set; } = string.Empty;
        public string Mode { get; set; } = string.Empty;
        public string AutoProfile { get; set; } = string.Empty;
        public double? RequiredIntelligence { get; set; }
        public double? SelectedIntelligence { get; set; }
        public double? TokensPerSecond { get; set; }
        public int? ProviderRenderedPromptTokens { get; private set; }
        public bool ManualLock { get; set; }
        public bool FellBackToStandard { get; set; }
        public string Reason { get; set; } = string.Empty;
        public ChatModelSelectionBasis? SelectionBasis { get; private set; }
        internal bool HasVerifiedLocalComparison => SelectionBasis == ChatModelSelectionBasis.VerifiedLocalComparison;
        // An older Core's diagnostic reason is not itself a typed evidence receipt.
        internal string? DisplayableReason => Reason?.Trim() == ChatModelSelectionBasisWire.LegacyRecommendationReason
            ? null : Reason;
        /// <summary>Why the audio/tool/computer step was routed as it was, when Core handled a modality before the text model.</summary>
        public string ModalityReason { get; set; } = string.Empty;

        internal ChatModelRouteInfo WithoutTurnBoundSelection()
        {
            if (!HasVerifiedLocalComparison) return this;
            var copy = (ChatModelRouteInfo)MemberwiseClone();
            copy.SelectionBasis = null;
            return copy;
        }

        public static ChatModelRouteInfo? TryParse(string data)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(data);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("parux_event", out JsonElement marker)
                    || marker.ValueKind != JsonValueKind.String
                    || marker.GetString() != "model_routed") return null;

                return new ChatModelRouteInfo
                {
                    SelectedModel = SanitizeModelName(ReadString(root, "selectedModel")),
                    AnnouncedRemoteModelId = ReadString(root, "locality") == ChatProvenance.RemoteLocality
                        ? ReadString(root, "selectedModel") : null,
                    Mode = ReadString(root, "mode") ?? "auto",
                    AutoProfile = ReadString(root, "autoProfile") ?? string.Empty,
                    RequiredIntelligence = ReadDouble(root, "requiredIntelligence"),
                    SelectedIntelligence = ReadDouble(root, "selectedIntelligence"),
                    TokensPerSecond = ReadDouble(root, "tokensPerSecond"),
                    ProviderRenderedPromptTokens = ReadProviderRenderedCount(root),
                    ManualLock = ReadBoolean(root, "manualLock"),
                    FellBackToStandard = ReadBoolean(root, "fellBackToStandard"),
                    Reason = ReadString(root, "reason") ?? string.Empty,
                    SelectionBasis = ReadSelectionBasis(root),
                    ModalityReason = ReadString(root, "modalityReason") ?? string.Empty
                };
            }
            catch (JsonException) { return null; }
        }

        internal static string? ReadVerifiedReplyHeader(System.Collections.Generic.IEnumerable<string>? values)
        {
            string[]? headers = values?.Take(2).ToArray();
            return headers is [string proof] && proof.Length == 32 && proof.All(System.Uri.IsHexDigit) ? proof : null;
        }

        internal static ChatModelRouteInfo? TryParseVerifiedUpgrade(string data, string? announcedRoute, string? routeProof)
        {
            if (announcedRoute is null || routeProof is not { Length: 32 }) return null;
            try
            {
                var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
                if (JsonNode.Parse(data, documentOptions: options) is not JsonObject upgrade
                    || JsonNode.Parse(announcedRoute, documentOptions: options) is not JsonObject announced
                    || upgrade["parux_event"] is not JsonValue marker
                    || !marker.TryGetValue<string>(out string? kind) || kind != ChatModelSelectionBasisWire.VerifiedReplyEvent
                    || upgrade["routeProof"] is not JsonValue receipt
                    || !receipt.TryGetValue<string>(out string? echoed) || echoed != routeProof)
                    return null;
                upgrade.Remove("routeProof");
                upgrade["parux_event"] = "model_routed";
                var verified = TryParse(upgrade.ToJsonString());
                upgrade.Remove("selectionBasis");
                return verified is { HasVerifiedLocalComparison: true } && JsonNode.DeepEquals(upgrade, announced)
                    ? verified : null;
            }
            catch (JsonException) { return null; }
        }

        private static string? ReadString(JsonElement root, string name) =>
            root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;

        private static double? ReadDouble(JsonElement root, string name) =>
            root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number
                && value.TryGetDouble(out double result) ? result : null;

        private static int? ReadProviderRenderedCount(JsonElement root)
        {
            if (ReadString(root, "mode") != "external" || ReadString(root, "network") != "loopback"
                || ReadString(root, "engineId") != "openai-compatible-local"
                || ReadString(root, "providerPromptCountBasis") != "provider_rendered")
                return null;
            return root.TryGetProperty("providerPromptTokens", out JsonElement value)
                && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int count)
                && count is > 0 and <= 131_072 ? count : null;
        }

        private static ChatModelSelectionBasis? ReadSelectionBasis(JsonElement root)
        {
            if (ReadString(root, "selectionBasis") != ChatModelSelectionBasisWire.VerifiedLocalComparison)
                return null;
            string? model = ReadString(root, "selectedModel");
            // Ambiguous typed evidence is ignored, without breaking receipt parsing
            // for older Core versions or for new, unknown selection bases.
            var seen = new System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal);
            if (root.EnumerateObject().Any(property => !seen.Add(property.Name))) return null;

            return ReadString(root, "mode") == RouteMode.Auto
                && ReadString(root, "autoProfile") == AutoIntelligenceProfile.Balanced
                && ReadString(root, "overrideMode") == ScopedRouteMode.Automatic
                && ReadString(root, "provider") == "local" && ReadString(root, "locality") == "local"
                && ReadString(root, "engineId") == "llama.cpp"
                && root.TryGetProperty("manualLock", out JsonElement manual) && manual.ValueKind == JsonValueKind.False
                && root.TryGetProperty("fellBackToStandard", out JsonElement roleFallback) && roleFallback.ValueKind == JsonValueKind.False
                && root.TryGetProperty("fallbackTrace", out JsonElement trace) && trace.ValueKind == JsonValueKind.Array
                && trace.GetArrayLength() == 0
                && !root.TryGetProperty("fallbackReason", out _)
                && !string.IsNullOrWhiteSpace(model) && ModelFileDisplayName.GetLeaf(model) == model
                ? ChatModelSelectionBasis.VerifiedLocalComparison : null;
        }

        private static bool ReadBoolean(JsonElement root, string name) =>
            root.TryGetProperty(name, out JsonElement value)
                && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                && value.GetBoolean();

        internal static string SanitizeModelName(string? model)
        {
            if (string.IsNullOrWhiteSpace(model)) return string.Empty;
            string normalized = model.Trim().Replace('\\', '/');
            string name = normalized[(normalized.LastIndexOf('/') + 1)..];
            return new string(name.Where(character => !char.IsControl(character)).ToArray());
        }
    }
}
