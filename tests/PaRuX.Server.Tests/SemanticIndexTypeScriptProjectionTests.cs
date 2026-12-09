using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SemanticIndexTypeScriptProjectionTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-ts-index-test-");
    private readonly string _repo;
    private readonly string _state;
    private readonly ContextGraphStore _graph;
    private readonly SemanticIndexV2Service _service;
    private Action? _beforePublish;
    private readonly SemanticIndexSyncRequest _request = new() { Aliases = new() { "fixture" }, VerifyAllHashes = true };

    public SemanticIndexTypeScriptProjectionTests()
    {
        _repo = _fixture.CreateSubdirectory("src").FullName;
        _state = _fixture.CreateSubdirectory("state").FullName;
        _graph = new ContextGraphStore(_state);
        _service = new SemanticIndexV2Service(_state, new RepoIndexService(_graph))
        { BeforePublishForTests = () => _beforePublish?.Invoke() };
        _service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = _repo });
    }

    [Fact]
    public void Optional_syntax_appends_to_unchanged_files_and_does_not_restart_on_no_op()
    {
        Write("model.mts", "export interface Packet { channel: string }\n");
        Write("other.cs", "public class OtherLanguage {}\n");
        _service.Sync(_request);
        string previous = Assert.Single(_graph.ListEntities("symbol"), symbol => symbol.Name == "Packet").Id;
        Assert.DoesNotContain(_graph.ListEntities("symbol"), symbol => symbol.Name == "channel");

        var parser = new FixtureParser();
        int starts = 0;
        _service.TypeScriptSourceForTests = _ => { starts++; return parser; };
        SemanticRepositorySyncResult updated = Assert.Single(_service.Sync(_request).Repositories);
        Assert.False(updated.FullRebuild);
        Assert.Equal(0, updated.ChangedFiles);
        Assert.Equal(previous, Assert.Single(_graph.ListEntities("symbol"), symbol => symbol.Name == "Packet").Id);
        string? metadata = Assert.Single(_graph.ListEntities("symbol"), symbol => symbol.Name == "channel").MetadataJson;
        Assert.Contains("model.mts", metadata);
        Assert.Contains("typescript-6.0.3", metadata);
        Assert.Single(parser.CallExtensions);
        Assert.Equal(".mts", parser.CallExtensions[0]);
        Assert.True(parser.Disposed);

        _service.Sync(_request);
        Assert.Equal(1, starts);
    }

    [Fact]
    public void Failed_optional_worker_does_not_witness_refresh_and_can_be_retried()
    {
        Write("model.cts", "export interface Packet { channel: string }\n");
        _service.Sync(_request);

        var failed = new FixtureParser { Fail = true };
        _service.TypeScriptSourceForTests = _ => failed;
        _service.Sync(_request);
        Assert.Single(failed.CallExtensions);
        Assert.DoesNotContain(_graph.ListEntities("symbol"), symbol => symbol.Name == "channel");
        Assert.True(failed.Disposed);

        var available = new FixtureParser();
        _service.TypeScriptSourceForTests = _ => available;
        _service.Sync(_request);
        Assert.Single(available.CallExtensions);
        Assert.Contains(_graph.ListEntities("symbol"), symbol => symbol.Name == "channel");
    }

    [Fact]
    public void Changed_TypeScript_projects_only_the_admitted_source_fingerprint()
    {
        Write("model.ts", "export interface Packet { channel: string }\n");
        _service.TypeScriptSourceForTests = _ => new FixtureParser();
        _service.Sync(_request);
        string old = Assert.Single(_graph.ListEntities("symbol"), symbol => symbol.Name == "channel").Id;

        Write("model.ts", "export interface Packet { runtime: string }\n");
        _beforePublish = () =>
            Write("model.ts", "export interface Packet { revised: string }\n");
        Assert.Throws<IOException>(() => _service.Sync(_request));
        Assert.Equal(old, Assert.Single(_graph.ListEntities("symbol"), symbol => symbol.Name == "channel").Id);
        Assert.DoesNotContain(_graph.ListEntities("symbol"), symbol => symbol.Name is "runtime" or "revised");

        _beforePublish = null;
        _service.Sync(_request);
        Assert.DoesNotContain(_graph.ListEntities("symbol"), symbol => symbol.Name == "channel");
        Assert.Contains(_graph.ListEntities("symbol"), symbol => symbol.Name == "revised");
    }

    [Fact]
    public void TypeScript_epoch_three_adds_accessor_rows_to_an_exact_unchanged_projection()
    {
        Write("model.ts", "export interface Packet { channel: string }\n" +
            "export interface Panel { get reading(): number; set reading(input: number); }\n");
        _service.TypeScriptSourceForTests = _ => new FixtureParser();
        _service.Sync(_request);
        string stable = Assert.Single(_graph.ListEntities("symbol"), symbol => symbol.Name == "Packet").Id;
        string fileId = Assert.Single(_graph.ListEntities("file"), row => row.Name == "model.ts").Id;
        Assert.DoesNotContain(_graph.ListEntities("symbol"), symbol => symbol.Name == "reading");

        using (var connection = new SqliteConnection(SqlitePoolIsolation.BuildConnectionString(
            Path.Combine(_state, "semantic-index-v2.db"), SqliteOpenMode.ReadWrite)))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE semantic_typescript_projection SET epoch=2 WHERE alias='fixture';";
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        var parser = new FixtureParser { IncludeAccessors = true };
        int starts = 0;
        _service.TypeScriptSourceForTests = _ => { starts++; return parser; };
        var refreshed = Assert.Single(_service.Sync(_request).Repositories);
        Assert.False(refreshed.FullRebuild);
        Assert.Equal(0, refreshed.ChangedFiles);
        Assert.Equal(stable, Assert.Single(_graph.ListEntities("symbol"), symbol => symbol.Name == "Packet").Id);
        Assert.Equal(fileId, Assert.Single(_graph.ListEntities("file"), row => row.Name == "model.ts").Id);
        var rows = _graph.ListEntities("symbol").Where(symbol => symbol.Name == "reading").ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Contains(rows, row => row.MetadataJson?.Contains("getter reading", StringComparison.Ordinal) == true);
        Assert.Contains(rows, row => row.MetadataJson?.Contains("setter reading", StringComparison.Ordinal) == true);
        _service.Sync(_request);
        Assert.Equal(1, starts);
    }

    public sealed class VerifiedLocalTypeScriptToolchainAttribute : FactAttribute
    {
        public VerifiedLocalTypeScriptToolchainAttribute()
        {
            if (Environment.GetEnvironmentVariable("PARUX_TYPESCRIPT_TEST_NODE") == null ||
                Environment.GetEnvironmentVariable("PARUX_TYPESCRIPT_TEST_WORKER") == null)
                Skip = "NOT RUN: requires an explicitly supplied verified Node and TypeScript worker in a local fixture.";
        }
    }

    [VerifiedLocalTypeScriptToolchain]
    public void Real_compiler_rows_reach_the_V2_index_using_the_ordered_pipe()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Write("view.tsx", "export interface Panel { controlCaption: string }\nexport const Card = () => <div />;\n");
        _service.TypeScriptSourceForTests = _ => OpenVerifiedLocalPipe();
        _service.Sync(_request, limit.Token);
        Assert.Contains("typescript-6.0.3", Assert.Single(_graph.ListEntities("symbol"),
            row => row.Name == "controlCaption").MetadataJson);
        Assert.Contains(_graph.ListEntities("symbol"), row => row.Name == "Card");

        Write("view.tsx", "export interface Panel { updatedCaption: string }\n");
        _service.Sync(_request, limit.Token);
        Assert.DoesNotContain(_graph.ListEntities("symbol"), row => row.Name == "controlCaption");
        Assert.Contains("typescript-6.0.3", Assert.Single(_graph.ListEntities("symbol"),
            row => row.Name == "updatedCaption").MetadataJson);
    }

    [VerifiedLocalTypeScriptToolchain]
    public void Upgraded_compiler_appends_bindings_from_an_unchanged_source_at_the_older_epoch()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Write("model.mts", "export interface Packet { channel: string }\n" +
            "export const { propertyKey: explicitLocal, nested: [firstLocal] } = payload;\n");
        _service.TypeScriptSourceForTests = _ => new FixtureParser();
        _service.Sync(_request, limit.Token);
        Assert.DoesNotContain(_graph.ListEntities("symbol"), symbol => symbol.Name == "explicitLocal");
        string stable = Assert.Single(_graph.ListEntities("symbol"), symbol => symbol.Name == "Packet").Id;

        // A legacy witness covers the same manifest and exact file bytes,
        // so only the optional declaration projection should be refreshed.
        using (var connection = new SqliteConnection(SqlitePoolIsolation.BuildConnectionString(
            Path.Combine(_state, "semantic-index-v2.db"), SqliteOpenMode.ReadWrite)))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE semantic_typescript_projection SET epoch=1 WHERE alias='fixture';";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        int starts = 0;
        _service.TypeScriptSourceForTests = _ => { starts++; return OpenVerifiedLocalPipe(); };
        SemanticRepositorySyncResult refreshed = Assert.Single(_service.Sync(_request, limit.Token).Repositories);
        Assert.False(refreshed.FullRebuild);
        Assert.Equal(0, refreshed.ChangedFiles);
        Assert.Equal(stable, Assert.Single(_graph.ListEntities("symbol"), symbol => symbol.Name == "Packet").Id);
        var symbols = _graph.ListEntities("symbol");
        Assert.Contains(symbols, symbol => symbol.Name == "explicitLocal");
        Assert.Contains(symbols, symbol => symbol.Name == "firstLocal");
        Assert.DoesNotContain(symbols, symbol => symbol.Name == "propertyKey");
        _service.Sync(_request, limit.Token);
        Assert.Equal(1, starts);
    }

    internal static ITypeScriptDeclarationSource OpenVerifiedLocalPipe()
    {
        string? node = Environment.GetEnvironmentVariable("PARUX_TYPESCRIPT_TEST_NODE");
        string? worker = Environment.GetEnvironmentVariable("PARUX_TYPESCRIPT_TEST_WORKER");
        if (string.IsNullOrEmpty(node) || string.IsNullOrEmpty(worker))
            throw new InvalidOperationException("Set both explicitly verified TypeScript test tooling paths.");
        return new ActualPipeFixture(node, worker);
    }

    private sealed class ActualPipeFixture : ITypeScriptDeclarationSource
    {
        private readonly System.Diagnostics.Process _child;
        private readonly TypeScriptSyntaxSession _session;

        internal ActualPipeFixture(string node, string worker)
        {
            Assert.True(Path.IsPathFullyQualified(node) && Path.IsPathFullyQualified(worker));
            var settings = TypeScriptSyntaxProcess.CreateStartInfo(node, worker, Path.GetDirectoryName(worker)!);
            _child = System.Diagnostics.Process.Start(settings) ?? throw new InvalidOperationException("Parser fixture could not start.");
            _session = new TypeScriptSyntaxSession(_child.StandardInput.BaseStream, _child.StandardOutput.BaseStream);
            _ = _child.StandardError.BaseStream.CopyToAsync(Stream.Null);
        }

        public bool IsAvailable => !_child.HasExited;
        public IReadOnlyList<TypeScriptSyntaxProtocol.Declaration>? TryRead(string extension, byte[] bytes, CancellationToken ct)
        {
            TypeScriptSyntaxProtocol.Reply reply = _session.ReadDeclarationsAsync(extension,
                System.Text.Encoding.UTF8.GetString(bytes), ct).WaitAsync(ct).GetAwaiter().GetResult();
            return reply.Status == "ok" ? reply.Declarations : null;
        }

        public void Dispose()
        {
            try
            {
                _child.StandardInput.Close();
                if (!_child.WaitForExit(500))
                {
                    _child.Kill();
                    _child.WaitForExit(1000);
                }
            }
            finally { _child.Dispose(); }
        }
    }

    private void Write(string name, string content) => File.WriteAllText(Path.Combine(_repo, name), content);

    public void Dispose()
    {
        try { _fixture.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class FixtureParser : ITypeScriptDeclarationSource
    {
        public bool IsAvailable { get; private set; } = true;
        public bool Fail { get; init; }
        public bool IncludeAccessors { get; init; }
        public bool Disposed { get; private set; }
        public List<string> CallExtensions { get; } = new();

        public IReadOnlyList<TypeScriptSyntaxProtocol.Declaration>? TryRead(string extension, byte[] bytes, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            CallExtensions.Add(extension);
            if (Fail) { IsAvailable = false; return null; }
            string text = System.Text.Encoding.UTF8.GetString(bytes);
            string member = new[] { "channel", "runtime", "revised" }.Single(candidate => text.Contains(candidate, StringComparison.Ordinal));
            List<TypeScriptSyntaxProtocol.Declaration> result =
            [
                new("Packet", "interface Packet", 1, 18),
                new(member, "property " + member, 1, 27)
            ];
            if (text.Contains("interface Panel", StringComparison.Ordinal))
            {
                result.Add(new("Panel", "interface Panel", 2, 18));
                if (IncludeAccessors)
                {
                    result.Add(new("reading", "getter reading", 2, 30));
                    result.Add(new("reading", "setter reading", 2, 53));
                }
            }
            return result;
        }

        public void Dispose() => Disposed = true;
    }
}
