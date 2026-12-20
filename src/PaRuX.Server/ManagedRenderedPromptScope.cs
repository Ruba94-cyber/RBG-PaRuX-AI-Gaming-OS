using System.Net;
using System.Text.Json.Nodes;

namespace PaRuX.Server;

/// <summary>A final prompt count is evidence only for one already published managed single-model
/// launch. The managed URL is not the identity of the process that rendered the prompt.</summary>
internal sealed record ManagedRenderedPromptScope(TextLaunchBinding Launch, Uri Endpoint, string RequestedAlias)
{
    internal static ManagedRenderedPromptScope? Capture(string? providerEndpoint, string managedEndpoint,
        JsonObject payload, TextLaunchBinding? launch)
    {
        string endpoint = (providerEndpoint ?? string.Empty).Trim().TrimEnd('/');
        if (endpoint != managedEndpoint.TrimEnd('/')
            || !Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttp
            || uri.Host != "127.0.0.1" || uri.AbsolutePath != "/" || uri.UserInfo.Length != 0
            || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || launch is not { Descriptor: { } descriptor, LaunchedPoolEntries.Count: 0, Vision: null }
            || descriptor.Backend is not ("text-cuda" or "text-vulkan")
            || descriptor.ModelAlias is not { Length: > 0 and <= 128 } actual
            || !actual.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            || !ExactTextModelProof.IsEligibleAbsolutePath(descriptor.ModelPath)
            || payload["model"] is not JsonValue id || !id.TryGetValue(out string? selected)
            || (selected != actual && selected != "local-default"))
            return null;

        // local-default is the ordinary Chat sentinel for the only resident
        // text file; it never binds an arbitrary named model or a model pool.
        return new(launch, uri, selected!);
    }

    internal bool OwnsSocket(IPEndPoint peer) =>
        peer.Address.Equals(IPAddress.Loopback) && peer.Port == Endpoint.Port;

    internal async Task<int?> CountAsync(JsonObject payload,
        Func<ManagedRenderedPromptScope, bool> current,
        Func<ManagedRenderedPromptScope, JsonObject, Func<bool>, CancellationToken, Task<int?>> count,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        bool Current() => !ct.IsCancellationRequested && current(this)
            && payload["model"] is JsonValue model && model.TryGetValue(out string? selected) && selected == RequestedAlias;
        if (!Current()) return null;

        int? measured = await count(this, payload, Current, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return measured is > 0 && Current() ? measured : null;
    }
}
