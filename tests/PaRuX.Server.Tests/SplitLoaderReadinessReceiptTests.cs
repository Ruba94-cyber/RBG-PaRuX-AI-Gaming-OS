using System.Collections.Immutable;
using Xunit;
using static PaRuX.Server.SplitLoaderReadinessReceipt;

namespace PaRuX.Server.Tests;

public sealed class SplitLoaderReadinessReceiptTests
{
    private static readonly DateTime Clock = new(2026, 6, 20, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Launch Child = new(Guid.Parse("d6f83530-baa2-47d8-9a8c-5f4f426ca1b9"),
        17, Clock.AddSeconds(-4).Ticks, "llama-cuda", new('a', 64));
    private static readonly Guid Volume = Guid.Parse("9e985000-ffb0-49eb-a877-4e878cdc4d05");
    private static Member A => new(1, Volume, new('a', 32), 8192, new('b', 64));
    private static Member B => new(2, Volume, new('b', 32), 4096, new('c', 64));
    private static HeldSet Held => new(new('d', 64), [A, B]);

    private static Receipt Observation() => new(Child, ComputeHeldSetSha256(Held)!, Capture.Complete,
        [
            new(1, Clock.AddSeconds(-3).Ticks, Child, EventKind.ReadOnlyMemberAccepted, B),
            new(2, Clock.AddSeconds(-2).Ticks, Child, EventKind.ReadOnlyMemberAccepted, A),
            new(3, Clock.AddSeconds(-1).Ticks, Child, EventKind.Ready, null)
        ]);

    [Fact]
    public void DistinctAuthorizedMembersMayBeOpenedOutOfIndexOrderButReadyMustBeLast()
    {
        Assert.Equal(Validation.ConsistentOnly, Validate(Child, Held, Observation(), Clock));
        Assert.Equal(ComputeHeldSetSha256(Held), ComputeHeldSetSha256(Held));
        Assert.NotEqual(ComputeHeldSetSha256(Held), ComputeHeldSetSha256(Held with { SourceSetSha256 = new('f', 64) }));
    }

    [Theory]
    [InlineData("unknown", "CaptureUnverified")]
    [InlineData("overflow", "CaptureUnverified")]
    [InlineData("lost", "CaptureUnverified")]
    [InlineData("no-receipt", "CaptureUnverified")]
    [InlineData("extra", "EventCountInvalid")]
    [InlineData("missing", "EventCountInvalid")]
    [InlineData("same-file", "MemberInvalid")]
    [InlineData("other-volume", "MemberInvalid")]
    [InlineData("other-file-id", "MemberInvalid")]
    [InlineData("wrong-pin", "MemberInvalid")]
    [InlineData("wrong-size", "MemberInvalid")]
    [InlineData("wrong-pid", "WrongLaunch")]
    [InlineData("wrong-start", "WrongLaunch")]
    [InlineData("wrong-attempt", "WrongLaunch")]
    [InlineData("wrong-backend", "WrongLaunch")]
    [InlineData("wrong-build", "WrongLaunch")]
    [InlineData("middle-event-launch", "WrongLaunch")]
    [InlineData("wrong-set", "WrongHeldSet")]
    [InlineData("gap", "SequenceInvalid")]
    [InlineData("duplicate-sequence", "SequenceInvalid")]
    [InlineData("older-than-launch", "SequenceInvalid")]
    [InlineData("future-observation", "SequenceInvalid")]
    [InlineData("backwards-clock", "SequenceInvalid")]
    [InlineData("ready-too-early", "ReadinessInvalid")]
    [InlineData("ready-has-member", "ReadinessInvalid")]
    [InlineData("no-ready", "ReadinessInvalid")]
    [InlineData("unknown-event", "ReadinessInvalid")]
    public void RefusesIncompleteOrInconsistentShape(string type, string wanted)
    {
        var baseline = Observation();
        var events = baseline.Events.ToArray();
        var receipt = baseline;
        switch (type)
        {
            case "unknown": receipt = receipt with { Coverage = Capture.Unknown }; break;
            case "overflow": receipt = receipt with { Coverage = Capture.Overflow }; break;
            case "lost": receipt = receipt with { Coverage = Capture.Lost }; break;
            case "extra": receipt = receipt with { Events = [.. events, events[2]] }; break;
            case "missing": receipt = receipt with { Events = [events[0], events[2]] }; break;
            case "same-file": events[0] = events[0] with { Member = A }; break;
            case "other-volume": events[0] = events[0] with { Member = B with { VolumeId = Guid.Empty } }; break;
            case "other-file-id": events[0] = events[0] with { Member = B with { FileId = new('f', 32) } }; break;
            case "wrong-pin": events[0] = events[0] with { Member = B with { PublisherSha256 = new('a', 64) } }; break;
            case "wrong-size": events[0] = events[0] with { Member = B with { SizeBytes = 8192 } }; break;
            case "wrong-pid": receipt = receipt with { Launch = Child with { ProcessId = 71 } }; break;
            case "wrong-start": receipt = receipt with { Launch = Child with { ProcessStartUtcTicks = Child.ProcessStartUtcTicks + 1 } }; break;
            case "wrong-attempt": receipt = receipt with { Launch = Child with { AttemptId = Guid.Empty } }; break;
            case "wrong-backend": receipt = receipt with { Launch = Child with { Backend = "llama-vulkan" } }; break;
            case "wrong-build": receipt = receipt with { Launch = Child with { BuildSha256 = new('b', 64) } }; break;
            case "middle-event-launch": events[1] = events[1] with { Launch = Child with { ProcessId = 71 } }; break;
            case "wrong-set": receipt = receipt with { HeldSetSha256 = new('c', 64) }; break;
            case "gap": events[1] = events[1] with { Sequence = 3 }; break;
            case "duplicate-sequence": events[1] = events[1] with { Sequence = 1 }; break;
            case "older-than-launch": events[0] = events[0] with { ObservedUtcTicks = Child.ProcessStartUtcTicks - 1 }; break;
            case "future-observation": events[2] = events[2] with { ObservedUtcTicks = Clock.Ticks + 1 }; break;
            case "backwards-clock": events[1] = events[1] with { ObservedUtcTicks = events[0].ObservedUtcTicks - 1 }; break;
            case "ready-too-early": events[1] = events[1] with { Kind = EventKind.Ready }; break;
            case "ready-has-member": events[2] = events[2] with { Member = A }; break;
            case "no-ready": events[2] = events[2] with { Kind = EventKind.ReadOnlyMemberAccepted }; break;
            case "unknown-event": events[0] = events[0] with { Kind = EventKind.Unknown }; break;
        }
        if (type is not ("extra" or "missing")) receipt = receipt with { Events = events.ToImmutableArray() };
        Assert.Equal(wanted, Validate(Child, Held, type == "no-receipt" ? null : receipt, Clock).ToString());
    }

    [Fact]
    public void ExpectedHeldSetCannotAliasMembersOrSupplyUnboundedCounts()
    {
        Assert.Null(ComputeHeldSetSha256(Held with { Members = [A, B with { FileId = A.FileId }] }));
        Assert.Null(ComputeHeldSetSha256(Held with { Members = [A, B with { Index = 1 }] }));
        Assert.Null(ComputeHeldSetSha256(Held with { Members = Enumerable.Repeat(A, 121).ToImmutableArray() }));
        Assert.Null(ComputeHeldSetSha256(Held with { Members = [A] }));
        Assert.Equal(Validation.ExpectedScopeInvalid, Validate(Child with { Backend = "unexpected/path" }, Held, Observation(), Clock));
    }
}
