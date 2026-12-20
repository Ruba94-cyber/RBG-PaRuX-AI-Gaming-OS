using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal sealed record ManagedAnthropicPromptCount(int InputTokens, int? MaxInputTokens);

public sealed partial class LocalApiServerService
{
    internal async Task<ManagedAnthropicPromptCount?> MeasureResidentAnthropicPromptAsync(
        JsonObject normalized, CancellationToken caller)
    {
        caller.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, _runtime.GamingCancellationToken);
        var ct = linked.Token;
        try
        {
            bool ProviderAvailable() => !ct.IsCancellationRequested && !_runtime.UsesExternalProvider
                && !_runtime.GamingMode && !_runtime.IsGamingEpochClosed
                && !GamingHardOffWatch.MarkerActive() && !HotModelPoolCatalog.IsActive && !CorporateMode.IsActive;
            if (!ProviderAvailable()) return null;

            string endpoint = _runtime.ProviderEndpoint.TrimEnd('/');
            if (!string.Equals(endpoint, LocalRuntimeService.CurrentManagedProviderEndpoint.TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase)
                || !Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri) || !uri.IsLoopback
                || uri.Scheme != Uri.UriSchemeHttp || uri.UserInfo.Length != 0
                || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                return null;

            TextLaunchBinding? launch = LocalAiProcessManager.GetVerifiedTextLaunchBinding();
            if (ManagedAnthropicCountScope.Capture(normalized, launch, VendorModelDefault,
                    LocalAiPaths.GetRoleOverride) is not { } review)
                return null;

            bool StillCurrent() => ProviderAvailable()
                && string.Equals(endpoint, _runtime.ProviderEndpoint.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
                && review.Matches(normalized, LocalAiProcessManager.GetVerifiedTextLaunchBinding(), VendorModelDefault,
                    LocalAiPaths.GetRoleOverride);

            if (!StillCurrent()) return null;
            // Bind every request to the same already resident listener. This
            // preflight does not call PrepareAsync or ask the router to load.
            using var http = new HttpClient(new ManagedRuntimeKeyHandler(AttestedLoopbackHttp.CreateHandler(
                server => server.Address.Equals(IPAddress.Loopback) && server.Port == uri.Port && StillCurrent()
                    ? [review.Launch.Identity] : Array.Empty<ExpectedPeerIdentity>(),
                allowUnattestedWhenPlatformUnsupported: false,
                connectedPeerCheck: ManagedListenerOwnership.IsConnectedPeerStrictlyOwnedBy)))
            { Timeout = TimeSpan.FromSeconds(3), MaxResponseContentBufferSize = ManagedAnthropicCountScope.MaximumPropsBytes };
            var counter = new RuntimeTokenCounter(http);
            return await review.MeasureAsync(normalized, StillCurrent,
                (payload, token) => counter.CountRenderedChatPromptCoreAsync(endpoint, payload, token),
                token => ManagedAnthropicCountScope.ReadPropsAsync(http, endpoint, token,
                    review.Alias, review.Launch.Descriptor!.ModelPath), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception) { return null; }
    }
}

/// <summary>One already resident fixed-role model. Neither automatic routing nor another model's context is evidence.</summary>
internal sealed record ManagedAnthropicCountScope(TextLaunchBinding Launch, string Role, string Alias)
{
    internal const int MaximumPropsBytes = 128 * 1024;

    internal static ManagedAnthropicCountScope? Capture(JsonObject normalized, TextLaunchBinding? launch,
        string vendorDefault, Func<string, string?> readRoleOverride)
    {
        if (launch is not { Descriptor: { } descriptor, LaunchedPoolEntries.Count: 0 }
            || descriptor.Backend is not ("text-cuda" or "text-vulkan")
            || descriptor.ModelAlias is not { Length: > 0 and <= 128 } alias
            || !alias.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            || !ExactTextModelProof.IsEligibleAbsolutePath(descriptor.ModelPath)
            || normalized["model"] is not JsonValue id || !id.TryGetValue(out string? requested)
            || Gateway.GatewayModelAliases.Resolve(requested, vendorDefault) is not
                { Automatic: false, Role: "standard" or "fast" or "reasoning" or "reviewer" } selection
            || !HasOnlyTextInput(normalized)
            || !ExactTextModelProof.SameAbsolutePath(descriptor.ModelPath, readRoleOverride(selection.Role)))
            return null;
        return new(launch, selection.Role, alias);
    }

    internal bool Matches(JsonObject normalized, TextLaunchBinding? current, string vendorDefault,
        Func<string, string?> readRoleOverride) =>
        ReferenceEquals(Launch, current)
        && normalized["model"] is JsonValue id && id.TryGetValue(out string? requested)
        && Gateway.GatewayModelAliases.Resolve(requested, vendorDefault) is { Automatic: false } selection
        && selection.Role == Role
        && ExactTextModelProof.SameAbsolutePath(Launch.Descriptor!.ModelPath, readRoleOverride(Role));

    private static bool HasOnlyTextInput(JsonObject normalized)
    {
        if (normalized["messages"] is not JsonArray { Count: > 0 } messages) return false;
        foreach (var item in messages)
        {
            if (item is not JsonObject message) return false;
            if (message["content"] is null) continue; // An inert tool call can carry no text.
            if (message["content"] is JsonValue text && text.TryGetValue(out string? _)) continue;
            if (message["content"] is not JsonArray blocks
                || blocks.Any(block => block is not JsonObject part
                    || part["type"] is not JsonValue kind || !kind.TryGetValue(out string? name) || name != "text"
                    || part["text"] is not JsonValue textPart || !textPart.TryGetValue(out string? _)))
                return false;
        }
        return true;
    }

    internal async Task<ManagedAnthropicPromptCount?> MeasureAsync(JsonObject normalized, Func<bool> current,
        Func<JsonObject, CancellationToken, Task<int?>> count, Func<CancellationToken, Task<int?>> readWindow,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !current()) return null;
        var payload = (JsonObject)normalized.DeepClone();
        payload["model"] = Alias;
        LocalApiServerService.GuardAgainstThinkingStarvation(payload);
        int? input = await count(payload, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested || !current() || input is not > 0) return null;
        int? window = await readWindow(ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested || !current()) return null;
        int reserve = LocalProtocolCompatibilityEndpoints.ChatInputReserveTokens;
        // A missing/malformed window cannot turn an observed tokenizer count
        // into a rejection or an inferred context capacity.
        return new(input.Value, window is int total && total > reserve ? total - reserve : null);
    }

    internal static async Task<int?> ReadPropsAsync(HttpClient http, string endpoint, CancellationToken ct,
        string? expectedAlias = null, string? expectedPath = null)
    {
        try
        {
            using var response = await http.GetAsync(endpoint + "/props", ct).ConfigureAwait(false);
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)
                || response.Content.Headers.NonValidated.Contains("Content-Encoding")
                || !RuntimeTokenCounter.TryReadWholeCountHeader(response, MaximumPropsBytes, out long? declared))
                return null;
            byte[] binary = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (binary.Length > MaximumPropsBytes || declared is long length && length != binary.Length)
                return null;
            return ParseContext(binary, expectedAlias, expectedPath);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException
            or NotSupportedException or JsonException or OperationCanceledException) { return null; }
    }

    internal static int? ParseContext(ReadOnlyMemory<byte> bytes, string? expectedAlias = null,
        string? expectedPath = null)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes,
                new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
            JsonElement root = document.RootElement;
            if (!RuntimeTokenCounter.IsSuccessfulCountShape(root) || HasAlias(root, "n_ctx")
                || HasAlias(root, "default_generation_settings") || HasAlias(root, "model_alias")
                || HasAlias(root, "model_path") || !Read(root, out int? flat)
                || (expectedAlias is not null && root.TryGetProperty("model_alias", out JsonElement alias)
                    && (alias.ValueKind != JsonValueKind.String || alias.GetString() != expectedAlias))
                || (expectedPath is not null && root.TryGetProperty("model_path", out JsonElement path)
                    && (path.ValueKind != JsonValueKind.String || !ExactTextModelProof.SameAbsolutePath(path.GetString(), expectedPath))))
                return null;
            if (!root.TryGetProperty("default_generation_settings", out JsonElement settings))
                return flat;
            if (settings.ValueKind != JsonValueKind.Object || HasAlias(settings, "n_ctx")
                || !Read(settings, out int? nested) || (flat is not null && nested is not null && flat != nested))
                return null;
            return nested ?? flat;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }

        static bool HasAlias(JsonElement element, string key) => element.EnumerateObject().Any(p => !p.NameEquals(key)
            && p.Name.Equals(key, StringComparison.OrdinalIgnoreCase));
        static bool Read(JsonElement element, out int? count)
        {
            count = null;
            if (!element.TryGetProperty("n_ctx", out JsonElement value)) return true;
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int tokens) || tokens <= 0)
                return false;
            count = tokens;
            return true;
        }
    }
}
