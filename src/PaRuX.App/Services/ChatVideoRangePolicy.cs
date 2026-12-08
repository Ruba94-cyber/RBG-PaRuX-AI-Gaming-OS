using System;

namespace PaRuX.Services;

internal readonly record struct ChatVideoRange(TimeSpan Start, TimeSpan End)
{
    internal TimeSpan Length => End - Start;
    internal bool HasEnded(TimeSpan current) => current >= End;
}

internal static class ChatVideoRangePolicy
{
    internal static bool SupportsDuration(TimeSpan duration) =>
        duration >= TimeSpan.FromMilliseconds(100) && duration <= TimeSpan.FromHours(2);

    internal static bool CanExport(ChatVideoRange range) => range.Start >= TimeSpan.Zero
        && range.End > range.Start && range.End <= TimeSpan.FromHours(2)
        && range.Length >= TimeSpan.FromMilliseconds(300) && range.Length <= TimeSpan.FromMinutes(2);

    internal static bool DurationMatches(ChatVideoRange range, TimeSpan outputDuration) =>
        CanExport(range) && outputDuration > TimeSpan.Zero
        && Math.Abs((outputDuration - range.Length).TotalMilliseconds) <= 150;

    internal static ChatVideoRange? Resolve(TimeSpan duration, TimeSpan? start, TimeSpan? end)
    {
        if (!SupportsDuration(duration) || start is not { } from || end is not { } to
            || from < TimeSpan.Zero || to > duration || to <= from || to - from < TimeSpan.FromMilliseconds(100))
            return null;
        return new(from, to);
    }
}
