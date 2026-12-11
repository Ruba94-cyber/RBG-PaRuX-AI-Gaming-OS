using System.Security.Cryptography;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaCompanionActivationLeaseTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-companion-lease-").FullName;
    private const string Checkpoint = "fixture.safetensors";

    private static MediaCompanionPlan Complete(params MediaCompanionItem[] items) => new()
    {
        MainFileName = Checkpoint, Type = "video", FamilyId = "wan2.2-ti2v-5b", Support = "supported",
        PlanHash = "deliberate old identity", Companions = items.ToList()
    };

    private MediaCompanionItem Put(string name = "fixture-encoder.safetensors", string folder = "text_encoders")
    {
        byte[] body = [1, 2, 3, 4];
        Directory.CreateDirectory(Path.Combine(_root, folder));
        File.WriteAllBytes(Path.Combine(_root, folder, name), body);
        return new MediaCompanionItem
        {
            Role = "text_encoder", Folder = folder, FileName = name, ClipType = "wan", State = "installed",
            InstalledSizeBytes = body.Length, Fetchable = true, PinnedSizeBytes = body.Length,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(body)), Repository = "fixture/encoder",
            RepositoryPath = "weights/encoder.safetensors", Revision = new string('a', 40)
        };
    }

    [Fact]
    public async Task Held_complete_set_matches_only_the_same_pins_and_is_invalid_after_disposal()
    {
        var first = Put();
        var second = Put("fixture-vae.safetensors", "vae");
        var (stamp, lease) = await MediaCompanionActivationLease.VerifyForActivationAsync(
            Complete(first, second), Checkpoint, _root, _ => "inventory", default);
        using (lease)
        {
            Assert.Equal("inventory", stamp);
            Assert.True(lease.Matches(Complete(second, first)));
            var changedPlan = Complete(first, second);
            changedPlan.MainFileName = "other.safetensors";
            Assert.False(lease.Matches(changedPlan));
            Assert.False(lease.Matches(Complete(first)));
            first.Revision = new string('b', 40);
            Assert.False(lease.Matches(Complete(first, second)));
        }
        first.Revision = new string('a', 40);
        Assert.False(lease.Matches(Complete(first, second)));
    }

    [Fact]
    public async Task Both_exact_files_keep_read_handles_until_the_activation_caller_finishes()
    {
        var first = Put();
        var second = Put("fixture-vae.safetensors", "vae");
        var plan = Complete(first, second);
        var (_, lease) = await MediaCompanionActivationLease.VerifyForActivationAsync(
            plan, Checkpoint, _root, _ => "inventory", default);
        using (lease)
        {
            Assert.True(lease.Matches(plan));
            foreach (var item in plan.Companions)
            {
                string path = Path.Combine(_root, item.Folder, item.FileName);
                Assert.Throws<IOException>(() => { using FileStream exclusive = OpenExclusive(path); });
            }
        }
        foreach (var item in plan.Companions)
        {
            using FileStream exclusive = OpenExclusive(Path.Combine(_root, item.Folder, item.FileName));
            Assert.Equal(item.PinnedSizeBytes, exclusive.Length);
        }
    }

    private static FileStream OpenExclusive(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.None);

    [Fact]
    public async Task Real_pinned_hash_refuses_same_sized_different_bytes_even_with_unchanged_inventory_stamp()
    {
        var item = Put();
        string path = Path.Combine(_root, item.Folder, item.FileName);
        var observed = File.GetLastWriteTimeUtc(path);
        byte[] modified = [4, 3, 2, 1];
        await File.WriteAllBytesAsync(path, modified);
        File.SetLastWriteTimeUtc(path, observed);
        await Assert.ThrowsAsync<IOException>(() => MediaCompanionActivationLease.VerifyForActivationAsync(
            Complete(item), Checkpoint, _root, _ => "unchanged-inventory", default));
        Assert.Equal(modified, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData("unpinned")]
    [InlineData("duplicate")]
    [InlineData("missing")]
    [InlineData("different-size")]
    [InlineData("wrong-folder")]
    public async Task Incomplete_or_ambiguous_plan_never_yields_an_activation_lease(string issue)
    {
        var item = Put();
        var plan = Complete(item);
        switch (issue)
        {
            case "unpinned": item.Sha256 = null; break;
            case "duplicate": plan.Companions.Add(item); break;
            case "missing": plan.Missing.Add(item); break;
            case "different-size": item.InstalledSizeBytes++; break;
            case "wrong-folder": item.Folder = "fixture-unmanaged"; break;
        }
        int reads = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => MediaCompanionActivationLease.VerifyForActivationAsync(
            plan, Checkpoint, _root, _ => { reads++; return "inventory"; }, default));
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task Inventory_change_after_verification_does_not_publish_an_activation_lease()
    {
        var item = Put();
        int reads = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => MediaCompanionActivationLease.VerifyForActivationAsync(
            Complete(item), Checkpoint, _root, _ => (++reads).ToString(), default));
        Assert.Equal(2, reads);
        using FileStream available = new(Path.Combine(_root,item.Folder,item.FileName), FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Equal(item.PinnedSizeBytes, available.Length);
    }

    [Fact]
    public async Task Cancellation_at_the_last_inventory_sample_releases_verified_files()
    {
        var item = Put();
        int reads = 0;
        using var cancelled = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MediaCompanionActivationLease.VerifyForActivationAsync(
            Complete(item), Checkpoint, _root, _ =>
            {
                if (++reads == 2) cancelled.Cancel();
                return "inventory";
            }, cancelled.Token));
        using FileStream available = new(Path.Combine(_root,item.Folder,item.FileName), FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Equal(item.PinnedSizeBytes, available.Length);
    }

    [Fact]
    public async Task Embedded_companionless_family_has_an_empty_exact_receipt()
    {
        var plan = Complete();
        plan.FamilyId = "sdxl"; plan.Type = "image";
        var (_, lease) = await MediaCompanionActivationLease.VerifyForActivationAsync(
            plan, Checkpoint, _root, _ => "inventory", default);
        using (lease) Assert.True(lease.Matches(plan));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
