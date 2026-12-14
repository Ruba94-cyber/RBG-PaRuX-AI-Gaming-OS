using PaRuX.Contracts;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace PaRuX.Services
{
    /// <summary>
    /// Pure, immutable presentation model for the answering model indicator in Simple mode.
    /// Never claims guaranteed answer quality; reflects honest router heuristics and evidence.
    /// </summary>
    public sealed class AnsweringModelDisplayInfo
    {
        public string ModelName { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string RoleOrMode { get; init; } = string.Empty;
        public string BadgeText { get; init; } = string.Empty;
        public string OneLineReason { get; init; } = string.Empty;
        public string AccessibleName { get; init; } = string.Empty;
        public string TooltipText { get; init; } = string.Empty;
        public bool HasRoute { get; init; }
    }

    /// <summary>
    /// Pure formatter for the Simple mode answering model label and one-line plain-language route reason.
    /// Satisfies Clean Room Spec:
    /// - Small accessible label with model name and role.
    /// - One-line plain-language route explanation.
    /// - Never claims a verified quality result.
    /// </summary>
    public static class AnsweringModelLabelFormatter
    {
        private const string QualityDisclaimer = "Note: Router estimates reflect selection heuristics and do not guarantee answer quality.";

        public static AnsweringModelDisplayInfo Format(ChatModelRouteInfo? route, bool? italian = null)
        {
            if (route is { IsComicReplyProjection: true })
            {
                bool it = italian ?? UiText.IsItalian;
                string model = route.SelectedModel;
                string display = model.Length == 0 ? (it ? "non registrato" : "not recorded") : FormatModelDisplayName(model);
                string badge = (it ? "Modello del fumetto: " : "Comic model: ") + display;
                string detail = ComicReplyDetail(route, it);
                return new AnsweringModelDisplayInfo
                {
                    ModelName = model,
                    DisplayName = display,
                    RoleOrMode = it ? "Testo del fumetto" : "Comic text",
                    BadgeText = badge,
                    OneLineReason = detail,
                    AccessibleName = badge + ". " + detail,
                    TooltipText = badge + "\n\n" + detail,
                    HasRoute = model.Length > 0
                };
            }

            if (route is { IsUnverifiedReplyRoute: true })
            {
                bool it = italian ?? UiText.IsItalian;
                string badge = UnverifiedReplyHeading(it);
                string detail = UnverifiedReplyDetail(it);
                return new AnsweringModelDisplayInfo
                {
                    BadgeText = badge,
                    OneLineReason = detail,
                    AccessibleName = badge + ". " + detail,
                    TooltipText = badge + "\n\n" + detail
                };
            }

            if (route == null || string.IsNullOrWhiteSpace(route.SelectedModel))
            {
                return new AnsweringModelDisplayInfo
                {
                    ModelName = string.Empty,
                    DisplayName = "Auto",
                    RoleOrMode = "Auto",
                    BadgeText = "Model: Auto",
                    OneLineReason = UiText.Pick("No message has been answered yet in this chat.", "Nessun messaggio ha ancora ricevuto risposta in questa chat."),
                    AccessibleName = "Answering model: Auto. No message answered yet.",
                    TooltipText = "Model: Auto\n\nNo message has been answered yet in this chat.\n\n" + QualityDisclaimer,
                    HasRoute = false
                };
            }

            string modelName = ChatModelRouteInfo.SanitizeModelName(route.SelectedModel);
            string displayName = FormatModelDisplayName(modelName);
            string roleOrMode = FormatRoleOrMode(route);
            string oneLineReason = FormatOneLineReason(route, italian);

            string badgeText = string.IsNullOrWhiteSpace(displayName)
                ? $"Model: Auto ({roleOrMode})"
                : $"Model: {displayName} ({roleOrMode})";

            string accessibleName = $"Answering model {displayName}, role {roleOrMode}. Route reason: {oneLineReason}";

            var tooltipBuilder = new StringBuilder();
            tooltipBuilder.AppendLine(badgeText);
            tooltipBuilder.AppendLine();
            tooltipBuilder.AppendLine(oneLineReason);

            if (route.SelectedIntelligence.HasValue)
            {
                tooltipBuilder.AppendLine($"Estimated capability fit: {(route.SelectedIntelligence.Value * 100).ToString("0", CultureInfo.InvariantCulture)}%.");
            }

            if (!route.HasVerifiedLocalComparison && route.TokensPerSecond.HasValue)
            {
                tooltipBuilder.AppendLine($"Benchmark speed: {route.TokensPerSecond.Value.ToString("0.0", CultureInfo.InvariantCulture)} tok/s.");
            }

            tooltipBuilder.AppendLine();
            tooltipBuilder.Append(QualityDisclaimer);

            return new AnsweringModelDisplayInfo
            {
                ModelName = modelName,
                DisplayName = displayName,
                RoleOrMode = roleOrMode,
                BadgeText = badgeText,
                OneLineReason = oneLineReason,
                AccessibleName = accessibleName,
                TooltipText = tooltipBuilder.ToString(),
                HasRoute = true
            };
        }

        internal static string UnverifiedReplyHeading(bool italian) =>
            italian ? "Provider e modello non verificati" : "Provider and model unverified";

        internal static string UnverifiedReplyDetail(bool italian) => italian
            ? "I dati della risposta non confermano quale provider o modello abbia risposto. Nessuna velocità è mostrata."
            : "The reply metadata does not establish which provider or model answered. No speed is shown.";

        internal static string ComicReplyDetail(ChatModelRouteInfo route, bool italian)
        {
            if (route.SelectedModel.Length == 0)
                return italian ? "Questa risposta del fumetto non contiene un modello registrato."
                    : "This comic reply has no recorded model.";
            string? backend = route.ComicTextRuntimeBackend switch
            {
                ComicStoryResponse.CudaTextBackend => "CUDA",
                ComicStoryResponse.VulkanTextBackend => "Vulkan",
                _ => null
            };
            if (backend is not null && route.ComicTextSelection == ComicStoryResponse.ReviewedResidentStandard)
                return italian
                    ? $"Per questa risposta testuale è stato usato il modello locale selezionato con «Usa in Chat», già in esecuzione nella corsia Standard (backend {backend}). Velocità non registrata."
                    : $"This text reply used the already-running local model selected via “Use in Chat”, in the Standard lane ({backend} backend). Speed was not recorded.";
            if (backend is not null && route.ComicTextRoles is { } roles)
            {
                string requested = ComicRoleLabel(roles.RequestedRole, italian);
                string resolved = ComicRoleLabel(roles.ResolvedRole, italian);
                string fallback = roles.UsedStandardFallback != true ? string.Empty
                    : italian ? " (ripiego sul ruolo Standard)" : " (Standard role fallback)";
                string? profile = roles.AutomaticProfile switch
                {
                    AutoIntelligenceProfile.Responsive => italian ? "Reattivo" : "Responsive",
                    AutoIntelligenceProfile.Balanced => italian ? "Bilanciato" : "Balanced",
                    AutoIntelligenceProfile.MaxIntelligence => italian ? "Massima intelligenza" : "Max intelligence",
                    AutoIntelligenceProfile.Custom => italian ? "Personalizzato" : "Custom",
                    _ => null
                };
                string evidence = italian
                    ? profile is null ? "Profilo e velocità non registrati."
                        : $"Profilo automatico: {profile}. Corsia Standard. Velocità non registrata."
                    : profile is null ? "Profile and speed were not recorded."
                        : $"Automatic profile: {profile}. Standard lane. Speed was not recorded.";
                return italian
                    ? $"Modello locale registrato per questa risposta testuale (backend {backend}). Ruolo richiesto: {requested}; ruolo usato: {resolved}{fallback}. {evidence}"
                    : $"Local model recorded for this text reply ({backend} backend). Requested role: {requested}; used role: {resolved}{fallback}. {evidence}";
            }
            if (backend is not null)
                return italian
                    ? $"Modello locale registrato per questa risposta testuale (backend {backend}). Il profilo, il motivo della scelta e la velocità non sono registrati."
                    : $"Local model recorded for this text reply ({backend} backend). The profile, selection reason and speed were not recorded.";
            return italian ? "Modello locale registrato per questa risposta testuale. Il profilo, il motivo della scelta e la velocità non sono registrati."
                : "Local model recorded for this text reply. The profile, selection reason and speed were not recorded.";
        }

        private static string ComicRoleLabel(string role, bool italian) => role switch
        {
            "reasoning" => italian ? "Ragionamento" : "Reasoning",
            "coding" => "Coding",
            "fast" => italian ? "Rapido" : "Fast",
            _ => "Standard" // Only an admitted closed receipt reaches this formatter.
        };

        /// <summary>
        /// Short per-message label for Simple mode ("Model: Name (Auto|Manual)"), or null when the message
        /// carries no model id, so the bubble shows nothing rather than a guessed name.
        /// </summary>
        public static string? Format(string? modelId, bool manualLock)
        {
            if (string.IsNullOrWhiteSpace(modelId)) return null;
            return $"Model: {FormatModelDisplayName(modelId)} ({(manualLock ? "Manual" : "Auto")})";
        }

        /// <summary>Italian form of <see cref="Format"/>: "Modello: Name (Auto|Manuale)".</summary>
        public static string? FormatItalian(string? modelId, bool manualLock)
        {
            if (string.IsNullOrWhiteSpace(modelId)) return null;
            return $"Modello: {FormatModelDisplayName(modelId)} ({(manualLock ? "Manuale" : "Auto")})";
        }

        public static string FormatModelDisplayName(string? modelName)
        {
            if (string.IsNullOrWhiteSpace(modelName)) return "Configured model";

            string clean = ChatModelRouteInfo.SanitizeModelName(modelName);
            if (string.IsNullOrWhiteSpace(clean)) return "Configured model";

            // Strip file extension (.gguf, .bin) for friendly compact display if present
            if (clean.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
                clean = clean.Substring(0, clean.Length - 5);
            else if (clean.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                clean = clean.Substring(0, clean.Length - 4);

            return clean.Trim();
        }

        public static string FormatRoleOrMode(ChatModelRouteInfo? route)
        {
            if (route == null) return "Auto";
            if (route.ManualLock) return "Manual";

            string mode = (route.Mode ?? string.Empty).Trim().ToLowerInvariant();
            if (mode == "manual") return "Manual";

            if (!string.IsNullOrWhiteSpace(route.AutoProfile))
            {
                string profile = route.AutoProfile.Trim().ToLowerInvariant() switch
                {
                    "responsive" => "Responsive",
                    "max_intelligence" => "Max intelligence",
                    "custom" => "Custom",
                    _ => "Balanced"
                };
                return "Auto · " + profile;
            }

            if (!string.IsNullOrWhiteSpace(route.Mode) && mode != "auto")
            {
                return char.ToUpperInvariant(route.Mode[0]) + route.Mode.Substring(1).ToLowerInvariant();
            }

            return "Auto · Balanced";
        }

        public static string FormatOneLineReason(ChatModelRouteInfo? route, bool? italian = null)
        {
            if (route == null) return UiText.Pick("No message has been answered yet in this chat.", "Nessun messaggio ha ancora ricevuto risposta in questa chat.");

            if (route.ManualLock)
                return "Manual lock: model was selected directly by user preference.";

            if (route.FellBackToStandard)
                return "Standard role used because the requested role was unavailable.";

            if (route.HasVerifiedLocalComparison)
                return UiText.Pick("Chosen using a verified local model comparison.",
                    "Scelto in base a un confronto verificato tra modelli locali.", italian ?? UiText.IsItalian);

            string? reason = route.DisplayableReason;
            if (!string.IsNullOrWhiteSpace(reason))
            {
                string sanitized = SanitizeSingleLine(reason);
                if (!string.IsNullOrWhiteSpace(sanitized))
                {
                    return sanitized.Length <= 140
                        ? sanitized
                        : sanitized.Substring(0, 139).TrimEnd() + "…";
                }
            }

            string profile = (route.AutoProfile ?? string.Empty).Trim().ToLowerInvariant();
            return profile switch
            {
                "responsive" => "Routed for responsive interaction prioritizing lower latency.",
                "max_intelligence" => "Routed for complex tasks prioritizing reasoning capability.",
                "custom" => "Routed according to custom auto-tuning thresholds.",
                _ => "Routed by balanced profile weighing capability and speed."
            };
        }

        private static string SanitizeSingleLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            string[] words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return string.Join(" ", words);
        }
    }
}
