using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace PaRuX.Server;

/// <summary>One turn may reuse one actual count for byte-identical input in the same verified provider launch.</summary>
internal sealed class RenderedToolPromptReuse
{
    private const int MaxFingerprintChars = 256 * 1024;
    private (string Endpoint, ExpectedPeerIdentity Identity, byte[] Fingerprint, int Count)? _proof;

    internal void Observe(string endpoint, ExpectedPeerIdentity? before, ExpectedPeerIdentity? after,
        JsonObject body, int? measuredCount)
    {
        _proof = null;
        if (before is not { ProcessId: > 0, StartTimeUtcTicks: > 0 } identity || before != after ||
            measuredCount is not > 0 || Fingerprint(body) is not { } fingerprint)
            return;
        _proof = (endpoint, identity, fingerprint, measuredCount.Value);
    }

    internal int? Take(string endpoint, ExpectedPeerIdentity? verifiedIdentity, JsonObject body, CancellationToken ct)
    {
        var proof = _proof;
        _proof = null;
        ct.ThrowIfCancellationRequested();
        if (proof is not { } saved || verifiedIdentity != saved.Identity ||
            !string.Equals(endpoint, saved.Endpoint, StringComparison.Ordinal) || Fingerprint(body) is not { } current ||
            !CryptographicOperations.FixedTimeEquals(saved.Fingerprint, current))
            return null;
        return saved.Count;
    }

    internal bool HasProof => _proof.HasValue;

    private static byte[]? Fingerprint(JsonObject body)
    {
        string input = RuntimeTokenCounter.SerializeRenderedPrompt(body);
        return input.Length <= MaxFingerprintChars ? SHA256.HashData(Encoding.UTF8.GetBytes(input)) : null;
    }
}
