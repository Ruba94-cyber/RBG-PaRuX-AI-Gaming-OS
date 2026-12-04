using System.Text;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SemanticFreshIntentTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-semantic-intent-");
    private string State => Path.Combine(_root.FullName, "state");
    private string Database => Path.Combine(State, "semantic-index-v2.db");
    private string Repo => Path.Combine(_root.FullName, "repo");
    private const string Alias = "repo";

    [Fact]
    public void Valid_reservation_binds_exact_typed_manifest_and_resumes_same_nonce_after_restart()
    {
        var service = Register();
        var expected = service.CaptureFreshRegistration(Alias, default)!;
        var projection = Prepare();
        var input = Manifest(projection);
        var intent = Assert.IsType<SemanticIndexV2Service.FreshIntent>(
            service.ReserveFreshIntent(expected, projection, input.Reverse().ToArray(), default));
        Assert.True(Guid.TryParseExact(intent.PublicationId, "N", out _));
        Assert.Equal(projection.Evidence.SnapshotSha256, intent.SnapshotSha256);
        Assert.Equal(64, intent.ManifestSha256.Length);
        Assert.Equal(input, intent.Manifest);

        input[0] = input[0] with { LastWriteTicks = 801 };
        Assert.Equal(800, intent.Manifest[0].LastWriteTicks);
        Assert.Throws<NotSupportedException>(() => ((IList<SemanticIndexV2Service.FreshManifestEntry>)intent.Manifest).Clear());

        var restarted = Service();
        Assert.Equal(expected, restarted.CaptureFreshRegistration(Alias, default));
        var surviving = restarted.InspectFreshIntent(expected, default)!;
        Assert.Equal(intent.PublicationId, surviving.PublicationId);
        Assert.Equal(intent.ManifestSha256, surviving.ManifestSha256);
        Assert.Equal(intent.Manifest, surviving.Manifest);
        Assert.Equal(intent.PublicationId,
            restarted.ReserveFreshIntent(expected, Prepare(), Manifest(projection), default)!.PublicationId);
        Assert.Equal("0|0|0", ReadActiveState());
        Assert.False(File.Exists(Path.Combine(State, "context-graph.db")));
    }

    [Fact]
    public void Different_manifest_or_snapshot_refuses_without_overwriting_or_publishing()
    {
        var service = Register();
        var expected = service.CaptureFreshRegistration(Alias, default)!;
        var original = Prepare();
        var input = Manifest(original);
        var first = service.ReserveFreshIntent(expected, original, input, default)!;

        var mismatchedSha = input.Select(row => row with { Sha256 = new string('A', 64) }).ToArray();
        Assert.Null(service.ReserveFreshIntent(expected, original, mismatchedSha, default));
        input[0] = input[0] with { LastWriteTicks = 801 };
        Assert.Null(service.ReserveFreshIntent(expected, original, input, default));
        var changed = Prepare(content: 8);
        Assert.Null(service.ReserveFreshIntent(expected, changed, Manifest(changed), default));
        Assert.Equal(first.PublicationId, service.InspectFreshIntent(expected, default)!.PublicationId);
        Assert.Equal("0|0|0", ReadActiveState());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Captured_registration_is_never_reused_after_rebind_or_delete_even_with_same_root_and_date(bool delete)
    {
        var service = Register();
        var expected = service.CaptureFreshRegistration(Alias, default)!;
        var projection = Prepare();
        var intent = service.ReserveFreshIntent(expected, projection, Manifest(projection), default)!;
        // Public registration now refuses these changes. Model explicit durable
        // identity drift in the owned fixture without weakening the ABA assertion.
        using (var connection = Open())
        using (var command = connection.CreateCommand())
        {
            string other = _root.CreateSubdirectory("other").FullName;
            command.Parameters.AddWithValue("$alias", Alias);
            if (delete)
                command.CommandText = "DELETE FROM semantic_repositories WHERE alias=$alias;";
            else
            {
                command.CommandText = "UPDATE semantic_repositories SET repository_root=$other WHERE alias=$alias;";
                command.Parameters.AddWithValue("$other", other);
            }
            Assert.Equal(1, command.ExecuteNonQuery());

            command.Parameters.Clear();
            command.CommandText = delete
                ? "INSERT INTO semantic_repositories(alias,repository_root,registered_utc) VALUES ($alias,$root,$time);"
                : "UPDATE semantic_repositories SET repository_root=$root,registered_utc=$time WHERE alias=$alias;";
            command.Parameters.AddWithValue("$alias", Alias);
            command.Parameters.AddWithValue("$root", Repo);
            command.Parameters.AddWithValue("$time", expected.RegisteredUtc);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        var restarted = Service();
        var current = restarted.CaptureFreshRegistration(Alias, default)!;
        Assert.Equal(expected.Root, current.Root);
        Assert.Equal(expected.RegisteredUtc, current.RegisteredUtc);
        Assert.NotEqual(expected.Epoch, current.Epoch);
        Assert.Null(restarted.InspectFreshIntent(expected, default));
        Assert.Null(restarted.InspectFreshIntent(current, default));
        Assert.Null(restarted.ReserveFreshIntent(expected, projection, Manifest(projection), default));
        Assert.Null(restarted.ReserveFreshIntent(current, projection, Manifest(projection), default));
        using var db = Open();
        using var old = db.CreateCommand();
        old.CommandText = "SELECT publication_id FROM semantic_fresh_intents WHERE alias='repo';";
        Assert.Equal(intent.PublicationId, old.ExecuteScalar());
        Assert.Equal("0|0|0", ReadActiveState());
    }

    [Fact]
    public void Pending_legacy_work_never_becomes_fresh_intent_and_does_not_clear_legacy_state()
    {
        var service = Register();
        var expected = service.CaptureFreshRegistration(Alias, default)!;
        using (var db = Open())
        using (var command = db.CreateCommand())
        {
            command.CommandText = "INSERT INTO semantic_pending(alias,relative_path) VALUES ('repo','previous.cs');";
            command.ExecuteNonQuery();
        }
        Assert.Null(service.CaptureFreshRegistration(Alias, default));
        var prepared = Prepare();
        Assert.Null(service.ReserveFreshIntent(expected, prepared, Manifest(prepared), default));
        Assert.Null(service.InspectFreshIntent(expected, default));
        Assert.Equal("0|1|0", ReadActiveState());
    }

    [Fact]
    public async Task Competing_instances_reserve_at_most_one_publication_nonce()
    {
        var firstService = Register();
        var secondService = Service();
        var expected = firstService.CaptureFreshRegistration(Alias, default)!;
        var first = Prepare();
        var second = Prepare(content: 8);
        var firstRows = Manifest(first);
        var secondRows = Manifest(second);
        var contenders = await Task.WhenAll(
            Task.Run(() => firstService.ReserveFreshIntent(expected, first, firstRows, default)),
            Task.Run(() => secondService.ReserveFreshIntent(expected, second, secondRows, default)));
        var winner = Assert.Single(contenders.OfType<SemanticIndexV2Service.FreshIntent>());
        Assert.Equal(winner.PublicationId, Service().InspectFreshIntent(expected, default)!.PublicationId);
        Assert.Equal("0|0|0", ReadActiveState());
    }

    [Fact]
    public void Read_only_inspection_never_creates_missing_manifest_database()
    {
        var expected = new SemanticIndexV2Service.FreshRegistration(Alias, Repo, "old", Guid.NewGuid().ToString("N"));
        Assert.False(File.Exists(Database));
        Assert.Null(Service().InspectFreshIntent(expected, default));
        Assert.False(Directory.Exists(State));
    }

    private SemanticIndexV2Service Register()
    {
        Directory.CreateDirectory(Repo);
        var service = Service();
        service.Register(new RegisterSemanticRepositoryRequest { Alias = Alias, RepositoryRoot = Repo });
        return service;
    }

    private SemanticIndexV2Service Service() => new(State, new RepoIndexService(new ContextGraphStore(State)));

    private RepoIndexStageEvidence.PreparedRepoProjection Prepare(int content = 7)
    {
        RepoIndexStageEvidence.InputFile[] files =
        [
            new("src/A.ts", Encoding.UTF8.GetBytes($"export function A() {{ return {content}; }}")),
            new("src/B.ts", "export function B() { return 2; }"u8.ToArray())
        ];
        return RepoIndexStageEvidence.PreparedRepoProjection.Prepare(Repo, files,
            RepoIndexStageEvidence.Build(Repo, files, default).SnapshotSha256, default);
    }

    private static SemanticIndexV2Service.FreshManifestEntry[] Manifest(RepoIndexStageEvidence.PreparedRepoProjection result) =>
        result.Sources.Select(row => new SemanticIndexV2Service.FreshManifestEntry(row.RelativePath, row.LengthBytes,
            800, row.Sha256)).ToArray();

    private string ReadActiveState()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT (SELECT COUNT(*) FROM semantic_files)||'|'||(SELECT COUNT(*) FROM semantic_pending)||'|'||(SELECT COUNT(*) FROM semantic_repositories WHERE last_synced_utc IS NOT NULL);";
        return Assert.IsType<string>(command.ExecuteScalar());
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Database);
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, "context-graph.db"));
        _root.Delete(recursive: true);
    }
}
