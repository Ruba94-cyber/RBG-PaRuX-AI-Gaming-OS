using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateRagStorageAdmissionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-rag-admission-" + Guid.NewGuid().ToString("N"));
    private string Server => Path.Combine(_root, "server");
    private string Database => Path.Combine(Server, "rag.db");

    [Fact]
    public void Rejected_admission_does_not_create_a_directory_file_or_schema()
    {
        var store = new RagStore(new EmbeddingService(Path.Combine(_root, "no-model")), Server)
        {
            CorporateStorageAdmissionForTests = path =>
            {
                Assert.Equal(Database, path);
                Assert.False(Directory.Exists(Server));
                throw new UnauthorizedAccessException("fixture refusal");
            }
        };

        Assert.Equal("fixture refusal", Assert.Throws<UnauthorizedAccessException>(() => store.ListSources()).Message);
        Assert.False(Directory.Exists(Server));
    }

    [Fact]
    public void Admission_runs_before_first_schema_and_before_every_reopen()
    {
        Directory.CreateDirectory(Server);
        int admissions = 0;
        var store = new RagStore(new EmbeddingService(Path.Combine(_root, "no-model")), Server)
        {
            CorporateStorageAdmissionForTests = path =>
            {
                Assert.Equal(Database, path);
                admissions++;
                if (admissions == 1) Assert.False(File.Exists(Database));
                if (admissions == 3) throw new UnauthorizedAccessException("fixture refusal");
            }
        };
        Assert.Empty(store.ListSources());
        Assert.True(new FileInfo(Database).Length > 0);
        Assert.Empty(store.ListSources());
        Assert.Equal("fixture refusal", Assert.Throws<UnauthorizedAccessException>(() => store.ListSources()).Message);
        Assert.Equal(3, admissions);
    }

    [Theory]
    [InlineData(@"\\example.invalid\PaRuXData")]
    [InlineData(@"\\?\C:\PaRuXData")]
    [InlineData("C:PaRuXData")]
    public void Non_native_drive_syntax_is_refused_without_canonicalization_or_probes(string data)
    {
        Assert.Throws<UnauthorizedAccessException>(() => CorporateRagStorageAdmission.PreflightLocalStorage(
            data, @"C:\PaRuXData\server\rag.db",
            _ => throw new InvalidOperationException("No canonicalizer call"),
            _ => throw new InvalidOperationException("No drive query"),
            _ => throw new InvalidOperationException("No metadata query")));
    }

    [Fact]
    public void A_nonlocal_drive_result_never_reaches_file_metadata_queries()
    {
        const string data = @"X:\Package\PaRuXData";
        Assert.Throws<UnauthorizedAccessException>(() => CorporateRagStorageAdmission.PreflightLocalStorage(
            data, data + @"\server\rag.db", path => path,
            drive =>
            {
                Assert.Equal(@"X:\", drive);
                return false;
            },
            _ => throw new InvalidOperationException("No metadata query on a nonlocal drive")));
    }

    [Fact]
    public void Directories_are_probed_in_ancestor_order_and_stop_at_the_first_refusal()
    {
        const string data = @"C:\Package\PaRuXData";
        List<string> checks = [];
        string Run(bool refusePackage) => CorporateRagStorageAdmission.PreflightLocalStorage(
            data, data + @"\server\rag.db", path => path, drive =>
            {
                checks.Add("drive " + drive);
                return true;
            },
            path =>
            {
                checks.Add(path);
                return !refusePackage || path != @"C:\Package";
            });

        Assert.Throws<UnauthorizedAccessException>(() => Run(true));
        Assert.Equal([@"drive C:\", @"C:\", @"C:\Package"], checks);

        checks.Clear();
        Assert.Equal(data + @"\server", Run(false));
        Assert.Equal([@"drive C:\", @"C:\", @"C:\Package", data, data + @"\server"], checks);
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Database);
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
