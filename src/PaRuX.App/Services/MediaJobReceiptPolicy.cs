using System;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class MediaJobReceiptPolicy
{
    internal static bool IsJobId(string? value) =>
        Guid.TryParseExact(value, "N", out Guid id) && id != Guid.Empty && value == id.ToString("N");

    internal static bool Matches(MediaJobStatus? receipt, string expectedId, string? expectedType) =>
        receipt is not null && IsJobId(expectedId) && receipt.Id == expectedId &&
        receipt.Type is "image" or "video" or "edit" or "img2img" or "inpaint" or "upscale" or "custom" or "imported" &&
        (expectedType is null || receipt.Type == expectedType);
}
