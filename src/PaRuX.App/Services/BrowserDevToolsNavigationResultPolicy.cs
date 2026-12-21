using System;
using System.Text.Json;

namespace PaRuX.Services
{
    internal enum BrowserNavigationReply { Unconfirmed, Acknowledged, LocalGuardEventObserved, DownloadReported, BrowserErrorReported }

    /// <summary>A bounded Page.navigate protocol acknowledgement is not proof
    /// that a page finished loading or that the operating system enforced egress.</summary>
    public static class BrowserDevToolsNavigationResultPolicy
    {
        private const int MaximumOpaqueId = 256;
        private const int MaximumErrorCharacters = 2048;

        public static bool IsSuccessful(JsonElement pageNavigateReply, bool interceptedBlockedRequest) =>
            Observe(pageNavigateReply, interceptedBlockedRequest) == BrowserNavigationReply.Acknowledged;

        internal static BrowserNavigationReply Observe(JsonElement pageNavigateReply, bool interceptedBlockedRequest)
        {
            // The local counter is independent of the CDP reply and currently
            // covers the observation window, not a particular request.
            if (interceptedBlockedRequest) return BrowserNavigationReply.LocalGuardEventObserved;
            if (pageNavigateReply.ValueKind != JsonValueKind.Object) return BrowserNavigationReply.Unconfirmed;
            const int Frame = 1, Loader = 2, Error = 4, Download = 8;
            int fields = 0;
            bool download = false;
            try
            {
                foreach (var property in pageNavigateReply.EnumerateObject())
                {
                    if (ObserveField(property, "frameId", Frame, OpaqueId)) continue;
                    if (ObserveField(property, "loaderId", Loader, OpaqueId)) continue;
                    if (ObserveField(property, "errorText", Error, ErrorText)) continue;
                    if (ObserveField(property, "isDownload", Download, IsBoolean))
                        download = property.Value.GetBoolean();
                }
            }
            catch (InvalidOperationException) { return BrowserNavigationReply.Unconfirmed; }

            if (download) return BrowserNavigationReply.DownloadReported;
            if ((fields & Error) != 0) return BrowserNavigationReply.BrowserErrorReported;
            return (fields & Frame) != 0 ? BrowserNavigationReply.Acknowledged : BrowserNavigationReply.Unconfirmed;

            bool ObserveField(JsonProperty property, string canonical, int bit, Func<JsonElement, bool> valid)
            {
                if (!property.Name.Equals(canonical, StringComparison.OrdinalIgnoreCase)) return false;
                if (property.Name != canonical || (fields & bit) != 0 || !valid(property.Value))
                    throw new InvalidOperationException();
                fields |= bit;
                return true;
            }
        }

        internal static string? Explain(BrowserNavigationReply reply) => reply switch
        {
            BrowserNavigationReply.Acknowledged => null,
            BrowserNavigationReply.LocalGuardEventObserved =>
                "PaRuX recorded a local browser guard rejection while checking this navigation. The navigation was not confirmed.",
            BrowserNavigationReply.DownloadReported =>
                "The browser reported a download rather than confirming page navigation. File creation was not verified.",
            BrowserNavigationReply.BrowserErrorReported =>
                "The browser reported a navigation error. The navigation was not confirmed.",
            _ => "The browser did not provide a complete navigation acknowledgement."
        };

        private static bool IsBoolean(JsonElement value) => value.ValueKind is JsonValueKind.True or JsonValueKind.False;

        private static bool OpaqueId(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= MaximumOpaqueId } text
                || string.IsNullOrWhiteSpace(text)) return false;
            foreach (char character in text)
                if (char.IsControl(character)) return false;
            return true;
        }

        private static bool ErrorText(JsonElement value) => value.ValueKind == JsonValueKind.String
            && value.GetString() is { Length: > 0 and <= MaximumErrorCharacters } text && !string.IsNullOrWhiteSpace(text);
    }
}
