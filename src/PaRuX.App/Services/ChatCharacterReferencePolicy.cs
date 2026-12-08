using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Models;

namespace PaRuX.Services;

internal static class ChatCharacterReferencePolicy
{
    internal const string Pin = "pin";
    internal const string Clear = "clear";
    internal const string Edit = "edit";
    internal const string Notice = "notice";
    internal const string Render = "render";
    internal const string Video = "video";
    internal const string VideoRender = "video-render";
    internal const long MaximumBytes = 20L * 1024 * 1024;

    private static readonly Regex SameCharacter = new(
        @"\b(?:same\s+character|stess[oa]\s+personaggi[oa]|medesimo\s+personaggio)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ShortCharacterEdit = new(
        @"^(?:mettigli|mettile|fagli\s+indossare|falle\s+indossare|put\s+him\s+in|put\s+her\s+in)\s+\S",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static (string? Action, string Prompt) Parse(string? text, RouteKind ordinaryRoute, bool hasPin = false)
    {
        string trimmed = text?.Trim() ?? string.Empty;
        const string command = "/character";
        if (trimmed.Equals(command, StringComparison.OrdinalIgnoreCase))
            return (Notice, string.Empty);
        if (trimmed.Length > command.Length && char.IsWhiteSpace(trimmed[command.Length])
            && trimmed.StartsWith(command, StringComparison.OrdinalIgnoreCase))
        {
            string prompt = trimmed[command.Length..].Trim();
            if (prompt.Equals(Pin, StringComparison.OrdinalIgnoreCase)) return (Pin, string.Empty);
            if (prompt.Equals(Clear, StringComparison.OrdinalIgnoreCase)) return (Clear, string.Empty);
            if (prompt.Equals(Video, StringComparison.OrdinalIgnoreCase)) return (Video, string.Empty);
            if (prompt.Length > Video.Length && char.IsWhiteSpace(prompt[Video.Length])
                && prompt.StartsWith(Video, StringComparison.OrdinalIgnoreCase))
                return (Video, prompt[Video.Length..].Trim());
            return (Edit, prompt);
        }

        if (ordinaryRoute == RouteKind.Video && SameCharacter.IsMatch(trimmed)) return (Video, trimmed);

        return ((ordinaryRoute is RouteKind.Image or RouteKind.ImageEdit) && SameCharacter.IsMatch(trimmed))
            || (hasPin && ShortCharacterEdit.IsMatch(trimmed)) ? (Edit, trimmed) : (null, trimmed);
    }

    internal static bool IsLocalTurn(ChatMessage message) =>
        message.CharacterReferenceAction is Pin or Clear or Edit or Notice or Render or Video or VideoRender;

    internal static bool IsOwnedBy(Conversation chat, ChatMessage message) =>
        !string.IsNullOrEmpty(chat.Id) && string.Equals(chat.Id, message.CharacterReferenceOwnerId, StringComparison.Ordinal);

    internal static bool CanRecoverMedia(Conversation chat, ChatMessage reply) =>
        !IsLocalTurn(reply) || (reply.Role == "assistant" && IsOwnedBy(chat, reply)
            && ((reply.CharacterReferenceAction == Render && reply.MediaJobKind == "edit")
                || (reply.CharacterReferenceAction == VideoRender && reply.MediaJobKind == "video"))
            && !reply.MediaChainVideoPending && chat.Messages.Contains(reply));

    internal static (ChatMediaRetryPlan? Plan, ChatAttachment? Source, string? Digest) PlanRenderRetry(
        Conversation chat, ChatMessage reply, long limit)
    {
        bool video = reply.CharacterReferenceAction == VideoRender;
        if ((!video && reply.CharacterReferenceAction != Render) || !CanRecoverMedia(chat, reply)
            || reply.MediaJobState is not (ChatMediaJobReconciler.Failed or ChatMediaJobReconciler.Cancelled))
            return default;

        int index = chat.Messages.IndexOf(reply);
        if (index < 1) return default;
        ChatMessage request = chat.Messages[index - 1];
        if (request.Role != "user" || request.CharacterReferenceAction != (video ? Video : Edit) || !IsOwnedBy(chat, request)
            || !IsDigest(request.CharacterReferenceDigest) || string.IsNullOrWhiteSpace(request.Content))
            return default;

        ChatAttachment? source = video ? SingleVideoStill(request.Attachments, limit) : SingleImage(request.Attachments, limit);
        if (source == null) return default;
        return (video ? new ChatMediaRetryPlan { RunVideo = true, Prompt = VideoPrompt(request.Content) }
            : new ChatMediaRetryPlan { RunEdit = true, EditType = "edit", Prompt = RenderPrompt(request.Content) },
            source, request.CharacterReferenceDigest);
    }

    internal static string RenderPrompt(string prompt) =>
        "Keep the same character's identity and distinctive visual features from the reference. " + prompt;

    internal static string VideoPrompt(string prompt) =>
        "Keep the same character's identity and distinctive visual features from the starting frame throughout this scene. " + prompt;

    internal static (ChatAttachment? Still, string? Digest) ChooseVideoStill(Conversation chat, long limit)
    {
        ChatMessage? pin = LastPin(chat);
        if (pin == null || !IsDigest(pin.CharacterReferenceDigest)) return default;
        int pinIndex = chat.Messages.IndexOf(pin);
        for (int i = chat.Messages.Count - 1; i > pinIndex + 1; i--)
        {
            ChatMessage render = chat.Messages[i];
            ChatMessage request = chat.Messages[i - 1];
            if (render.Role != "assistant" || render.IsError || render.IsStreaming
                || render.CharacterReferenceAction != Render || !IsOwnedBy(chat, render)
                || render.MediaJobKind != "edit" || render.MediaJobState != ChatMediaJobReconciler.Completed
                || string.IsNullOrEmpty(render.MediaJobId)
                || request.Role != "user" || request.CharacterReferenceAction != Edit || !IsOwnedBy(chat, request)
                || !string.Equals(request.CharacterReferenceDigest, pin.CharacterReferenceDigest, StringComparison.OrdinalIgnoreCase))
                continue;
            // Do not jump to a different shot if this scene's image is malformed or missing.
            ChatAttachment? still = SingleVideoStill(render.Attachments, limit);
            return still?.MediaJobId == render.MediaJobId && IsDigest(render.CharacterReferenceDigest)
                ? (still, render.CharacterReferenceDigest) : default;
        }
        return default;
    }

    internal static bool IsVideoOutput(string? mediaType) => mediaType?.ToLowerInvariant() is "video/mp4" or "video/webm";

    internal static ChatAttachment? SingleVideoStill(IReadOnlyList<ChatAttachment>? input, long limit)
    {
        ChatAttachment? image = SingleImage(input, limit);
        return (image?.MediaType?.ToLowerInvariant() is "image/png" or "image/jpeg" or "image/webp") ? image : null;
    }

    internal static bool HasPin(Conversation chat) => LastPin(chat) != null;

    internal static (ChatAttachment? Image, string? Digest) ChooseEditSource(
        Conversation chat, IReadOnlyList<ChatAttachment>? input, long limit)
    {
        // Explicit attachments are authoritative; malformed or ambiguous input
        // never falls back to the pin and never implicitly changes it.
        if (input is { Count: > 0 }) return (SingleImage(input, limit), null);
        ChatMessage? pin = LastPin(chat);
        return pin != null && IsDigest(pin.CharacterReferenceDigest)
            ? (SingleImage(pin.Attachments, limit), pin.CharacterReferenceDigest) : (null, null);
    }

    private static ChatMessage? LastPin(Conversation chat)
    {
        for (int i = chat.Messages.Count - 1; i >= 0; i--)
        {
            ChatMessage message = chat.Messages[i];
            if (message.Role != "user" || !IsOwnedBy(chat, message)) continue;
            if (message.CharacterReferenceAction == Clear) return null;
            if (message.CharacterReferenceAction == Pin) return message;
        }
        return null;
    }

    internal static bool IsDigest(string? value) =>
        value is { Length: 64 } && System.Linq.Enumerable.All(value, char.IsAsciiHexDigit);

    internal static bool IsManagedSource(ChatAttachment image, string attachments, string generatedImages)
    {
        try
        {
            string path = Path.GetFullPath(image.LocalPath);
            string? parent = Path.GetDirectoryName(path);
            StringComparison pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (path.StartsWith(@"\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)
                || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _)
                || !(string.Equals(parent, Path.GetFullPath(attachments), pathComparison)
                    || string.Equals(parent, Path.GetFullPath(generatedImages), pathComparison)))
                return false;
            return (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0
                && (File.GetAttributes(parent!) & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static ChatAttachment? SingleImage(IReadOnlyList<ChatAttachment>? input, long limit)
    {
        if (input is not { Count: 1 } || input[0] is not { } image
            || !IsSupportedType(image.MediaType) || string.IsNullOrWhiteSpace(image.LocalPath)
            || image.SizeBytes <= 0 || image.SizeBytes > Math.Min(limit, MaximumBytes)) return null;

        return new ChatAttachment
        {
            Id = image.Id, FileName = image.FileName, MediaType = image.MediaType,
            LocalPath = image.LocalPath, SizeBytes = image.SizeBytes, MediaJobId = image.MediaJobId
        };
    }

    internal static async Task<string> CaptureDigestAsync(ChatAttachment image, long limit, CancellationToken ct) =>
        Convert.ToHexString(SHA256.HashData(await ReadBytesAsync(image, limit, ct).ConfigureAwait(false)));

    internal static async Task<string> ReadSourceAsync(ChatAttachment image, string? expectedDigest, long limit, CancellationToken ct)
    {
        if (!IsDigest(expectedDigest))
            throw new IOException("The character reference has no captured identity.");
        byte[] bytes = await ReadBytesAsync(image, limit, ct).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(expectedDigest!)))
            throw new IOException("The character reference no longer matches the original image.");
        return Convert.ToBase64String(bytes);
    }

    private static async Task<byte[]> ReadBytesAsync(ChatAttachment image, long limit, CancellationToken ct)
    {
        long size = image.SizeBytes;
        if (size <= 0 || size > Math.Min(limit, MaximumBytes) || !IsSupportedType(image.MediaType))
            throw new IOException("The character reference is not a supported image within the size limit.");
        await using var input = new FileStream(image.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length != size) throw new IOException("The character reference size changed.");
        var bytes = new byte[(int)size];
        await input.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (await input.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0 || !MatchesSignature(bytes, image.MediaType))
            throw new IOException("The character reference changed or is not a supported image.");
        return bytes;
    }

    private static bool IsSupportedType(string? type) => type?.ToLowerInvariant() is
        "image/png" or "image/jpeg" or "image/webp" or "image/bmp";

    private static bool MatchesSignature(ReadOnlySpan<byte> bytes, string type) => type.ToLowerInvariant() switch
    {
        "image/png" => bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
        "image/jpeg" => bytes.StartsWith(new byte[] { 255, 216, 255 }),
        "image/webp" => bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8),
        "image/bmp" => bytes.StartsWith("BM"u8),
        _ => false
    };
}
