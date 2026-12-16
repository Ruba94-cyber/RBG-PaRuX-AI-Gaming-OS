namespace PaRuX.Server;

/// <summary>Admission to a separate, launch-attested native Ollama replay request.</summary>
internal static class OllamaManagedReasoningReplay
{
    internal static bool TryBindCurrent(TextLaunchBinding? launch, string? selector,
        Func<string, string?> readConfiguredRolePath, out string alias, out string role)
    {
        alias = role = string.Empty;
        // Attest support before even consulting persisted role configuration.
        if (!TryGetAlias(launch, launch?.Descriptor?.ModelPath, out string candidate)
            || selector?.StartsWith("parux-", StringComparison.OrdinalIgnoreCase) != true
            || Gateway.GatewayModelAliases.Resolve(selector) is not { Role: { } configuredRole, Automatic: false }
            || configuredRole == CodingModelSelectionService.CodingRole
            || !ExactTextModelProof.SameAbsolutePath(launch!.Descriptor!.ModelPath, readConfiguredRolePath(configuredRole)))
            return false;

        alias = candidate;
        role = configuredRole;
        return true;
    }

    internal static bool TryGetAlias(TextLaunchBinding? launch, string? routedPath, out string alias)
    {
        alias = string.Empty;
        // The managed llama reasoning-history benchmark exercises this switch
        // with a separate reasoning_content message field. An owned port or a
        // caller-selected model name alone cannot establish that capability.
        if (launch is not { Descriptor: { } descriptor, LaunchedPoolEntries.Count: 0 }
            || !descriptor.Arguments.Contains("--reasoning-preserve", StringComparer.Ordinal)
            || !ExactTextModelProof.IsEligibleAbsolutePath(descriptor.ModelPath)
            || !ExactTextModelProof.SameAbsolutePath(descriptor.ModelPath, routedPath)
            || descriptor.ModelAlias is not { Length: > 0 and <= 128 } candidate
            || !candidate.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            return false;
        alias = candidate;
        return true;
    }
}
