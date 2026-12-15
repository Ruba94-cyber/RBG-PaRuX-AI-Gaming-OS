using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace PaRuX.Server;

/// <summary>Structural validation only. A passing synthetic/caller-supplied receipt proves no native
/// observation, freshness, or authority to launch. A supported collector must attest the origin and
/// loss/overflow state independently, and the caller must still own the held set and child.</summary>
internal static class SplitLoaderReadinessReceipt
{
    private const int MaximumMembers = 120;

    internal sealed record Launch(Guid AttemptId, int ProcessId, long ProcessStartUtcTicks, string Backend, string BuildSha256);
    internal sealed record Member(int Index, Guid VolumeId, string FileId, long SizeBytes, string PublisherSha256);
    internal sealed record HeldSet(string SourceSetSha256, ImmutableArray<Member> Members);
    internal enum Capture { Unknown, Complete, Overflow, Lost }
    internal enum EventKind { Unknown, ReadOnlyMemberAccepted, Ready }
    internal sealed record Event(long Sequence, long ObservedUtcTicks, Launch Launch, EventKind Kind, Member? Member);
    internal sealed record Receipt(Launch Launch, string HeldSetSha256, Capture Coverage, ImmutableArray<Event> Events);

    internal enum Validation
    {
        ConsistentOnly,
        ExpectedScopeInvalid,
        CaptureUnverified,
        WrongLaunch,
        WrongHeldSet,
        EventCountInvalid,
        SequenceInvalid,
        MemberInvalid,
        ReadinessInvalid
    }

    internal static string? ComputeHeldSetSha256(HeldSet set)
    {
        var members = set.Members;
        if (!IsLowerHex(set.SourceSetSha256, 64) || members.IsDefault || members.Length is < 2 or > MaximumMembers)
            return null;

        var canonical = new StringBuilder("parux-held-split-set.v1\n").Append(set.SourceSetSha256).Append('\n');
        var identities = new HashSet<(Guid Volume, string File)>();
        for (int index = 0; index < members.Length; index++)
        {
            var member = members[index];
            if (member is null || member.Index != index + 1 || member.VolumeId == Guid.Empty
                || !IsLowerHex(member.FileId, 32) || !member.FileId.Any(c => c != '0')
                || member.SizeBytes <= 0 || !IsLowerHex(member.PublisherSha256, 64)
                || !identities.Add((member.VolumeId, member.FileId)))
                return null;
            canonical.Append(FormattableString.Invariant(
                $"{member.Index}|{member.VolumeId:N}|{member.FileId}|{member.SizeBytes}|{member.PublisherSha256}\n"));
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
    }

    internal static Validation Validate(Launch expected, HeldSet held, Receipt? receipt, DateTime observedUtc)
    {
        if (expected.AttemptId == Guid.Empty || expected.ProcessId <= 0 || observedUtc.Kind != DateTimeKind.Utc
            || expected.ProcessStartUtcTicks <= DateTime.UnixEpoch.Ticks || expected.ProcessStartUtcTicks > observedUtc.Ticks
            || expected.Backend is not { Length: >= 1 and <= 64 }
            || expected.Backend.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_')
            || !IsLowerHex(expected.BuildSha256, 64) || ComputeHeldSetSha256(held) is not { } expectedDigest)
            return Validation.ExpectedScopeInvalid;
        if (receipt is not { Coverage: Capture.Complete }) return Validation.CaptureUnverified;
        if (receipt.Launch != expected) return Validation.WrongLaunch;
        if (!string.Equals(receipt.HeldSetSha256, expectedDigest, StringComparison.Ordinal))
            return Validation.WrongHeldSet;
        var events = receipt.Events;
        if (events.IsDefault || events.Length != held.Members.Length + 1)
            return Validation.EventCountInvalid;

        var seen = new bool[held.Members.Length];
        long priorTicks = expected.ProcessStartUtcTicks;
        for (int index = 0; index < events.Length; index++)
        {
            var entry = events[index];
            if (entry is null || entry.Sequence != index + 1 || entry.ObservedUtcTicks < priorTicks
                || entry.ObservedUtcTicks > observedUtc.Ticks)
                return Validation.SequenceInvalid;
            priorTicks = entry.ObservedUtcTicks;
            if (entry.Launch != expected) return Validation.WrongLaunch;

            if (index == held.Members.Length)
                return entry.Kind == EventKind.Ready && entry.Member is null
                    ? Validation.ConsistentOnly : Validation.ReadinessInvalid;
            if (entry.Kind != EventKind.ReadOnlyMemberAccepted) return Validation.ReadinessInvalid;
            if (entry.Member is not { Index: > 0 } member || member.Index > seen.Length
                || seen[member.Index - 1] || member != held.Members[member.Index - 1])
                return Validation.MemberInvalid;
            seen[member.Index - 1] = true;
        }
        return Validation.ReadinessInvalid;
    }

    private static bool IsLowerHex(string? value, int length) => value is not null && value.Length == length
        && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
