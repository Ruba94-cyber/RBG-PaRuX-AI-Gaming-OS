using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateExpiredPairingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-expired-pairing-").FullName;
    private string Registry => Path.Combine(_root, "registry.json");
    private DateTime _now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private RemoteAccessService Open() => new(Registry, () => _now,
        _ => throw new InvalidOperationException("No network adapter reading"),
        () => throw new InvalidOperationException("No certificate reading"));

    [Fact]
    public void Removes_only_the_reviewed_expired_pairing_and_persists_across_reopen()
    {
        var service = Open();
        var expired = Device(100);
        var otherExpired = Device(101);
        var active = Device(1);
        service.ImportDevicesForBackup([expired, otherExpired, active]);
        var review = service.CaptureExpiredPairingInventory()!;
        Assert.Equal(2, review.Pairings.Length);
        Assert.DoesNotContain(review.Pairings, row => row.Id == active.Id);
        Assert.Null(service.RemoveReviewedExpiredPairing(new(review.Revision, active.Id)));
        var confirmed = service.RemoveReviewedExpiredPairing(new(review.Revision, expired.Id));
        Assert.Equal(expired.Id, confirmed!.RemovedId);
        Assert.Equal(review.Revision, confirmed.ReviewedRevision);
        Assert.Null(service.RemoveReviewedExpiredPairing(new(review.Revision, otherExpired.Id)));
        Assert.Equal(otherExpired.Id, Assert.Single(Open().CaptureExpiredPairingInventory()!.Pairings).Id);
        Assert.True(Open().IsDevicePaired(active.Id));
    }

    [Fact]
    public void Replacement_registry_and_new_core_invalidate_review_even_if_displayed_row_matches()
    {
        var service = Open();
        var original = Device(100);
        service.ImportDevicesForBackup([original]);
        var review = service.CaptureExpiredPairingInventory()!;
        var restored = Device(100);
        restored.Id = original.Id;
        service.ImportDevicesForBackup([restored]);

        Assert.Null(service.RemoveReviewedExpiredPairing(new(review.Revision, original.Id)));
        var latest = service.CaptureExpiredPairingInventory()!;
        Assert.Equal(original.Id, Assert.Single(latest.Pairings).Id);
        Assert.Null(Open().RemoveReviewedExpiredPairing(new(latest.Revision, restored.Id)));
        Assert.Equal(original.Id, Assert.Single(Open().CaptureExpiredPairingInventory()!.Pairings).Id);
    }

    [Fact]
    public void Current_expiry_is_rechecked_under_the_write_lock()
    {
        var service = Open();
        var device = Device(90);
        service.ImportDevicesForBackup([device]);
        var review = service.CaptureExpiredPairingInventory()!;
        Assert.Single(review.Pairings);
        _now = _now.AddMinutes(-1);
        Assert.Null(service.RemoveReviewedExpiredPairing(new(review.Revision, device.Id)));
        Assert.True(service.IsDevicePaired(device.Id));
    }

    [Fact]
    public void Ambiguous_and_unreadable_registries_cannot_be_reviewed()
    {
        var service = Open();
        var device = Device(100);
        service.ImportDevicesForBackup([device, device]);
        Assert.Null(service.CaptureExpiredPairingInventory());
        File.WriteAllText(Registry, "malformed fixture");
        Assert.Null(Open().CaptureExpiredPairingInventory());
        Assert.Equal("malformed fixture", File.ReadAllText(Registry));
    }

    [Fact]
    public void Oversized_registry_is_unavailable_and_is_not_truncated_into_a_review()
    {
        var service = Open();
        service.ImportDevicesForBackup(Enumerable.Range(0, 501).Select(i => Device(100 + i)).ToList());
        Assert.Null(service.CaptureExpiredPairingInventory());
        Assert.Null(Open().CaptureExpiredPairingInventory());
    }

    [Fact]
    public void Failed_disk_write_does_not_remove_the_reviewed_pairing_or_retire_a_retryable_review()
    {
        var service = Open();
        var device = Device(100);
        service.ImportDevicesForBackup([device]);
        var review = service.CaptureExpiredPairingInventory()!;
        Directory.CreateDirectory(Registry + ".tmp");
        Assert.ThrowsAny<Exception>(() => service.RemoveReviewedExpiredPairing(new(review.Revision, device.Id)));
        Assert.Equal(device.Id, Assert.Single(service.CaptureExpiredPairingInventory()!.Pairings).Id);
        Assert.Equal(device.Id, Assert.Single(Open().CaptureExpiredPairingInventory()!.Pairings).Id);
        Directory.Delete(Registry + ".tmp");
        Assert.NotNull(service.RemoveReviewedExpiredPairing(new(review.Revision, device.Id)));
    }

    private RemoteAccessService.PairedDevice Device(int days) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Name = "Fixture phone",
        TokenHash = new string('1', 64),
        CreatedUtc = _now.AddDays(-days)
    };

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
