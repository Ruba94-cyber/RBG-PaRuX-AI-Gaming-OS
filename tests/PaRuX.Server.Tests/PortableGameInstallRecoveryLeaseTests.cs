using PaRuX.Server.Orchestration.Gaming;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using Xunit;
using Journal = PaRuX.Server.Orchestration.Gaming.Downloads.PortableGameInstallIntentJournal;

namespace PaRuX.Server.Tests;

public sealed class PortableGameInstallRecoveryLeaseTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-portable-review-lease-").FullName;
    private string Managed => Path.Combine(_root, "managed");
    private string Lease => Path.Combine(Managed, ".parux-portable.lock");
    private ManualGameLibrary Library => new(Path.Combine(_root, "library.json"));
    private PortableGameInstallService Make() => new(Library, () => false, () => default, Managed);

    [Fact]
    public void Recovery_review_defers_while_install_owns_the_lease_and_retries_read_only()
    {
        Directory.CreateDirectory(Managed);
        Guid operation = Guid.NewGuid();
        var service = Make();
        using (new FileStream(Lease, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            Journal.Prepare(Managed, operation, new string('a', 64), 100, "Fixture.exe", default);
            Assert.Throws<PortableGameInstallService.PortableInstallBusyException>(() => service.ReviewInterruptedInstalls(default));
        }

        string record = Assert.Single(Directory.GetFiles(Path.Combine(Managed, ".parux-portable-intents")));
        string before = File.ReadAllText(record);
        var row = Assert.Single(service.ReviewInterruptedInstalls(default).Entries);
        Assert.Equal(operation.ToString("N"), row.OperationId);
        Assert.Equal("PreparedNoFilesystemObserved", row.State);
        Assert.Equal(before, File.ReadAllText(record));
        Assert.Equal(0L, new FileInfo(Lease).Length);
        Assert.Empty(Library.List());
    }

    [Fact]
    public void A_missing_lease_for_existing_intents_does_not_create_one_or_claim_interruption()
    {
        Directory.CreateDirectory(Managed);
        Journal.Prepare(Managed, Guid.NewGuid(), new string('a', 64), 100, "Fixture.exe", default);
        Assert.Throws<InvalidDataException>(() => Make().ReviewInterruptedInstalls(default));
        Assert.False(File.Exists(Lease));
        Assert.Single(Directory.GetFiles(Path.Combine(Managed, ".parux-portable-intents")));
    }

    [Fact]
    public void An_unused_install_root_is_empty_without_creating_a_lease()
    {
        Assert.Empty(Make().ReviewInterruptedInstalls(default).Entries);
        Assert.False(Directory.Exists(Managed));
        Directory.CreateDirectory(Managed);
        Assert.Empty(Make().ReviewInterruptedInstalls(default).Entries);
        Assert.Empty(Directory.GetFileSystemEntries(Managed));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
