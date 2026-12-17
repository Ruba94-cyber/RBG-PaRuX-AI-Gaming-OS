using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace PaRuX.Services
{
    /// <summary>The command channel was retired by PaRuX; this is not a native process or network verdict.</summary>
    internal sealed class BrowserControlRetiredException : InvalidOperationException
    {
        internal BrowserControlRetiredException() : base(
            "PaRuX retired this developer-browser control session after detecting an uncontrolled child target. Browser exit and network blocking were not verified.") { }
    }

    /// <summary>
    /// Network observations are sent back into local agent context. URL query
    /// strings, fragments and embedded userinfo can carry session credentials.
    /// Preserve origin/path for debugging without persisting those values in
    /// model-visible evidence. This is not a substitute for log redaction.
    /// </summary>
    public static class BrowserNetworkEvidencePolicy
    {
        private const string Unavailable = "[browser response] (event parameters unavailable)";
        private static readonly string[] ResponseSourceFields = ["fromDiskCache", "fromPrefetchCache", "fromServiceWorker"];

        internal const string CaptureUnavailable = "Developer browser response capture is unavailable.";
        internal const string UncontrolledTarget = "[policy] Uncontrolled browser child target detected; browser exit not verified.";
        internal const string UncontrolledTargetShutdownUnconfirmed = "[policy] Browser shutdown could not be confirmed.";
        private const string CaptureScope = "Partial developer-browser response and local policy observations. Reported response sources do not verify whether traffic went over the wire. This is not a complete network trace or proof of OS-level egress confinement.";

        /// <summary>Label even an empty capture as partial; it cannot establish that no traffic occurred.</summary>
        internal static string RenderCapture(string[] sanitizedEvents) =>
            CaptureScope + "\n" + (sanitizedEvents.Length == 0
                ? "(no browser responses or policy events captured)" : string.Join("\n", sanitizedEvents.TakeLast(160)));

        /// <summary>Render the admitted response metadata only. Never fall back to raw
        /// CDP data, since a malformed event can still contain credential-bearing headers.</summary>
        internal static string RenderResponseEvent(JsonElement parameters)
        {
            if (parameters.ValueKind != JsonValueKind.Object
                || !parameters.TryGetProperty("response", out JsonElement response)
                || response.ValueKind != JsonValueKind.Object
                || !response.TryGetProperty("url", out JsonElement url)
                || url.ValueKind != JsonValueKind.String)
                return Unavailable;

            try
            {
                string status = response.TryGetProperty("status", out JsonElement rawStatus)
                    && rawStatus.ValueKind == JsonValueKind.Number && rawStatus.TryGetDouble(out double code)
                    && code is >= 100 and <= 599 && code == Math.Truncate(code)
                    ? " " + ((int)code).ToString(CultureInfo.InvariantCulture) : string.Empty;
                string? mime = response.TryGetProperty("mimeType", out JsonElement rawMime)
                    && rawMime.ValueKind == JsonValueKind.String ? rawMime.GetString() : null;
                return "[browser response" + status + "] " + DisplayUrl(url.GetString())
                    + (SafeMime(mime) ? " (" + mime + ")" : string.Empty)
                    + RenderResponseSource(response);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
            {
                return Unavailable;
            }
        }

        // A Chromium response can be synthesized or served from a cache.
        // These CDP fields describe how the browser reports serving it. Even
        // positive cache flags cannot attest that no network traffic occurred.
        private static string RenderResponseSource(JsonElement response)
        {
            const string unknown = " [browser source unconfirmed]";
            int seen = 0, reported = 0;
            foreach (JsonProperty property in response.EnumerateObject())
            {
                string name = property.Name;
                for (int i = 0; i < ResponseSourceFields.Length; i++)
                {
                    if (!string.Equals(name, ResponseSourceFields[i], StringComparison.OrdinalIgnoreCase)) continue;
                    int bit = 1 << i;
                    if ((seen & bit) != 0 || !string.Equals(name, ResponseSourceFields[i], StringComparison.Ordinal)
                        || property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return unknown;
                    seen |= bit;
                    if (property.Value.ValueKind == JsonValueKind.True) reported |= bit;
                    break;
                }
            }

            return reported switch
            {
                1 => " [browser reports disk cache]",
                2 => " [browser reports prefetch cache]",
                4 => " [browser reports service worker]",
                > 0 => " [browser reports multiple response sources]",
                _ => unknown
            };
        }

        private static bool SafeMime(string? value)
        {
            if (value is not { Length: >= 3 and <= 127 }) return false;
            int slash = value.IndexOf('/');
            if (slash < 1 || slash == value.Length - 1) return false;
            for (int i = 0; i < value.Length; i++)
            {
                if (i == slash) continue;
                if (value[i] is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9'
                    or '!' or '#' or '$' or '&' or '^' or '_' or '.' or '+' or '-'))
                    return false;
            }
            return true;
        }

        public static string DisplayUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "(unknown URL)";
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed))
                return "(invalid URL)";
            if (parsed.Scheme is not ("http" or "https" or "ws" or "wss"))
                return "(non-web URL)";
            try
            {
                var builder = new UriBuilder(parsed)
                {
                    Query = string.Empty,
                    Fragment = string.Empty,
                    UserName = string.Empty,
                    Password = string.Empty
                };
                string safe = builder.Uri.GetLeftPart(UriPartial.Path);
                return safe.Length <= 250 ? safe : safe[..250] + "…";
            }
            catch (UriFormatException)
            {
                return "(invalid URL)";
            }
        }
    }
}
