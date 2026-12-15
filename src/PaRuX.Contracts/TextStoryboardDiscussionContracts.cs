using System;
using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;

namespace PaRuX.Contracts;

/// <summary>Bounded scene identity echoed verbatim. Core does not attest to Desktop history custody.</summary>
public sealed record StoryboardDiscussionIdentity(string ConversationId, string ScopeId, string? ActivationId,
    string BoardRevision, int SceneNumber, string SceneId, string SceneRevision)
{
    internal bool IsValid() => CanonicalId(ConversationId) && CanonicalId(ScopeId)
        && (ActivationId is null || CanonicalId(ActivationId)) && CanonicalId(SceneId) && CanonicalId(SceneRevision)
        && SceneNumber is >= 1 and <= 12 && BoardRevision is { Length: 64 } revision && IsHex(revision);

    internal static bool CanonicalId(string? id) =>
        Guid.TryParseExact(id, "N", out var value) && value != Guid.Empty && value.ToString("N") == id;

    private static bool IsHex(string text)
    {
        foreach (char ch in text)
            if (!char.IsAsciiHexDigit(ch)) return false;
        return true;
    }
}

/// <summary>Read-only scene discussion. No route selector, attachment, skill, tool, file or media operation.</summary>
public sealed record StoryboardDiscussionRequest(string RequestId, StoryboardDiscussionIdentity Identity,
    string Title, string Still, string Motion, string Question)
{
    private static readonly JsonSerializerOptions CanonicalJson = new(JsonSerializerDefaults.Web);

    public string RequestSha256() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this, CanonicalJson)));

    internal bool IsValid() => StoryboardDiscussionIdentity.CanonicalId(RequestId) && Identity?.IsValid() == true
        && ValidLine(Title, 96) && ValidLine(Still, 1000) && ValidLine(Motion, 1000) && ValidLine(Question, 600);

    internal static bool ValidLine(string? value, int maximum)
    {
        if (value is not { Length: > 0 } || value.Length > maximum || string.IsNullOrWhiteSpace(value)
            || !value.AsSpan().SequenceEqual(value.AsSpan().Trim())) return false;
        ReadOnlySpan<char> rest = value;
        while (!rest.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(rest, out var rune, out int count) != OperationStatus.Done
                || Rune.IsControl(rune) || rune.Value is 0x2028 or 0x2029) return false;
            rest = rest[count..];
        }
        return true;
    }
}

public sealed record StoryboardDiscussionResponse(string RequestId, StoryboardDiscussionIdentity Identity,
    string RequestSha256, string Reply, string ModelFile, string RuntimeBackend, string TextSelection);
