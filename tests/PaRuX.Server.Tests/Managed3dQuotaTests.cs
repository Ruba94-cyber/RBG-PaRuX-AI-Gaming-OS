using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class Managed3dQuotaTests
{
    [Fact]
    public void Fresh_and_legacy_settings_use_default_but_exact_owned_value_is_read()
    {
        using var root = new Fixture();
        Assert.Equal(350L * 1024 * 1024 * 1024, ManagedDesktopStorageQuota.ReadOwnerLimit(root.Root));
        File.WriteAllText(root.Settings, """{"Theme":"Dark","Nested":{"StorageQuotaGigabytes":399}}""");
        Assert.Equal(350L * 1024 * 1024 * 1024, ManagedDesktopStorageQuota.ReadOwnerLimit(root.Root));
        File.WriteAllText(root.Settings, """{"StorageQuotaGigabytes":10,"Theme":"Dark"}""");
        Assert.Equal(10L * 1024 * 1024 * 1024, ManagedDesktopStorageQuota.ReadOwnerLimit(root.Root));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{\"StorageQuotaGigabytes\":\"10\"}")]
    [InlineData("{\"StorageQuotaGigabytes\":9}")]
    [InlineData("{\"StorageQuotaGigabytes\":401}")]
    [InlineData("{\"storageQuotaGigabytes\":10}")]
    [InlineData("{\"StorageQuotaGigabytes\":10,\"StorageQuotaGigabytes\":400}")]
    public void Malformed_out_of_range_or_ambiguous_owned_setting_does_not_get_a_larger_default(string json)
    {
        using var root = new Fixture();
        File.WriteAllText(root.Settings, json);
        var ex = Assert.Throws<InvalidDataException>(() => ManagedDesktopStorageQuota.ReadOwnerLimit(root.Root));
        Assert.Contains("saved storage quota", ex.Message);
        Assert.DoesNotContain(root.Root, ex.Message);
    }

    [Fact]
    public void Missing_primary_with_existing_backup_and_oversized_primary_fail_closed()
    {
        using var root = new Fixture();
        File.WriteAllText(root.Settings + ".bak", """{"StorageQuotaGigabytes":10}""");
        Assert.Throws<InvalidDataException>(() => ManagedDesktopStorageQuota.ReadOwnerLimit(root.Root));
        File.WriteAllBytes(root.Settings, new byte[ManagedDesktopStorageQuota.MaximumSettingsBytes + 1]);
        Assert.Throws<InvalidDataException>(() => ManagedDesktopStorageQuota.ReadOwnerLimit(root.Root));
    }

    [Fact]
    public void Counts_one_3d_root_and_staging_once_crediting_only_the_exact_old_output()
    {
        using var root = new Fixture();
        File.WriteAllBytes(root.Stage, new byte[11]);
        File.WriteAllBytes(root.Destination, new byte[19]);
        File.WriteAllBytes(Path.Combine(root.MeshRoot, "another.obj"), new byte[7]);
        Directory.CreateDirectory(Path.Combine(root.Root, "generated", "audio"));
        File.WriteAllBytes(Path.Combine(root.Root, "generated", "audio", "song.wav"), new byte[3]);
        Directory.CreateDirectory(Path.Combine(root.Root, "runtime"));
        File.WriteAllBytes(Path.Combine(root.Root, "runtime", "not-an-output"), new byte[99]);
        Assert.Single(ManagedDesktopStorageQuota.Categories(root.Root), c => c.Path == root.MeshRoot);
        Assert.Equal(40, ManagedDesktopStorageQuota.SampleProjected3dBytes(root.Root, root.Stage, root.Destination, false, 11, default));
        Assert.Equal(21, ManagedDesktopStorageQuota.SampleProjected3dBytes(root.Root, root.Stage, root.Destination, true, 11, default));
        Assert.Equal(40, ManagedDesktopStorageQuota.SampleProjected3dBytes(root.Root, root.Stage,
            Path.Combine(root.MeshRoot, "not-existing.obj"), true, 11, default));
    }

    [Fact]
    public async Task Both_staged_publication_paths_keep_previous_bytes_when_owner_setting_cannot_be_confirmed()
    {
        using var root = new Fixture();
        File.WriteAllText(root.Settings, """{"storageQuotaGigabytes":10}""");
        byte[] previous = [0xAF, 0x11];
        File.WriteAllBytes(root.Destination, previous);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ThreedExportService.PublishExportAsync(root.Destination, root.MeshRoot, new byte[4], default,
                admitStagedOutput: (stage, bytes, ct) => ManagedDesktopStorageQuota.Require3dPublication(
                    root.Root, stage, root.Destination, true, bytes, ct)));
        Assert.Equal(previous, File.ReadAllBytes(root.Destination));
        string newGlb = Path.Combine(root.MeshRoot, "new.glb");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ThreedTextTo3dPipeline.PublishGeneratedGlbAsync(newGlb, new byte[4], () => { }, default,
                (stage, bytes, ct) => ManagedDesktopStorageQuota.Require3dPublication(root.Root, stage, newGlb, false, bytes, ct)));
        Assert.Equal(new[] { root.Destination }, Directory.GetFiles(root.MeshRoot));
    }

    [Fact]
    public void Missing_stage_or_incomplete_inventory_never_grants_admission()
    {
        using var root = new Fixture();
        Assert.Throws<InvalidDataException>(() => ManagedDesktopStorageQuota.Require3dPublication(
            root.Root, root.Stage, root.Destination, true, 11, default));
        File.WriteAllBytes(root.Stage, new byte[4]);
        File.WriteAllBytes(Path.Combine(root.Root, "attachments"), new byte[2]); // Root is not a directory.
        Assert.Throws<InvalidDataException>(() => ManagedDesktopStorageQuota.Require3dPublication(
            root.Root, root.Stage, root.Destination, true, 4, default));
    }

    [Fact]
    public void Invalid_escaped_owner_setting_names_are_reported_without_raw_text()
    {
        using var root = new Fixture();
        File.WriteAllText(root.Settings, """{"StorageQuotaGigabytes":10,"bad\uD800":5}""");
        var ex = Assert.Throws<InvalidDataException>(() => ManagedDesktopStorageQuota.ReadOwnerLimit(root.Root));
        Assert.Equal("PaRuX could not verify the saved storage quota. Open Settings and save a valid quota before exporting 3D files.", ex.Message);
        Assert.Null(ex.InnerException);
    }

    [Fact]
    public void Exact_staged_length_is_required_even_when_the_path_is_seen()
    {
        using var root = new Fixture();
        File.WriteAllBytes(root.Stage, new byte[4]);
        Assert.Throws<InvalidDataException>(() => ManagedDesktopStorageQuota.Require3dPublication(
            root.Root, root.Stage, root.Destination, true, 5, default));
        Assert.Throws<InvalidDataException>(() => ManagedDesktopStorageQuota.Require3dPublication(
            root.Root, root.Stage, root.Destination, true, 3, default));
        ManagedDesktopStorageQuota.Require3dPublication(root.Root, root.Stage, root.Destination, true, 4, default);
    }

    [Fact]
    public void Limit_changed_or_corrupted_during_scan_cannot_admit_publication()
    {
        using var root = new Fixture();
        File.WriteAllBytes(root.Stage, new byte[4]);
        const string initial = """{"StorageQuotaGigabytes":10}""";
        File.WriteAllText(root.Settings, initial);
        var changed = Assert.Throws<InvalidDataException>(() => ManagedDesktopStorageQuota.Require3dPublication(
            root.Root, root.Stage, root.Destination, true, 4, default,
            afterScanForTests: () => File.WriteAllText(root.Settings, """{"StorageQuotaGigabytes":11}""")));
        Assert.Contains("changed", changed.Message);

        File.WriteAllText(root.Settings, initial);
        var unreadable = Assert.Throws<InvalidDataException>(() => ManagedDesktopStorageQuota.Require3dPublication(
            root.Root, root.Stage, root.Destination, true, 4, default,
            afterScanForTests: () => File.WriteAllText(root.Settings, "{")));
        Assert.Contains("could not verify", unreadable.Message);
    }

    private sealed class Fixture : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("parux-3d-quota-fixture-").FullName;
        internal string Settings => Path.Combine(Root, "settings.json");
        internal string MeshRoot => Path.Combine(Root, "generated", "3d");
        internal string Stage => Path.Combine(MeshRoot, "test.partial");
        internal string Destination => Path.Combine(MeshRoot, "existing.obj");
        public Fixture() => Directory.CreateDirectory(MeshRoot);
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
