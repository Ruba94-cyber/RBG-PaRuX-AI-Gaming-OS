using System.Diagnostics;
using System.Text;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SemanticIndexPythonProjectionTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-python-index-test-");
    private readonly string _repo;
    private readonly ContextGraphStore _graph;
    private readonly SemanticIndexV2Service _service;
    private readonly SemanticIndexSyncRequest _request = new() { Aliases = new() { "fixture" }, VerifyAllHashes = true };
    private Action? _beforePublish;

    public SemanticIndexPythonProjectionTests()
    {
        _repo = _fixture.CreateSubdirectory("src").FullName;
        string state = _fixture.CreateSubdirectory("state").FullName;
        _graph = new ContextGraphStore(state);
        _service = new SemanticIndexV2Service(state, new RepoIndexService(_graph))
        { BeforePublishForTests = () => _beforePublish?.Invoke() };
        _service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = _repo });
    }

    [Fact]
    public void OptionalSyntaxPreservesPriorIdsAndSkipsWorkerOnAnUnchangedSync()
    {
        Write("model.py", "class Board:\n    async def Kelvin(self): pass\n");
        Write("other.go", "package fixture\nfunc GoOnly() {}\n");
        _service.Sync(_request);
        string previous = Symbol("Board").Id;
        Assert.DoesNotContain(_graph.ListEntities("symbol"), symbol => symbol.Name == "Kelvin");

        int starts = 0;
        var parser = new FixtureParser();
        _service.PythonSourceForTests = _ => { starts++; return parser; };
        SemanticRepositorySyncResult updated = Assert.Single(_service.Sync(_request).Repositories);
        Assert.False(updated.FullRebuild);
        Assert.Equal(0, updated.ChangedFiles);
        Assert.Equal(previous, Symbol("Board").Id);
        Assert.Contains("python-3.15.1", Symbol("Kelvin").MetadataJson);
        Assert.Contains("async def Board.Kelvin", Symbol("Kelvin").MetadataJson);
        Assert.Single(parser.Reads);
        Assert.True(parser.Disposed);

        _service.Sync(_request);
        Assert.Equal(1, starts);
    }

    [Fact]
    public void FailedOptionalWorkerDoesNotWitnessRefresh()
    {
        Write("model.py", "class Board:\n    async def Kelvin(self): pass\n");
        _service.Sync(_request);
        var failed = new FixtureParser { Fail = true };
        _service.PythonSourceForTests = _ => failed;
        _service.Sync(_request);
        Assert.Single(failed.Reads);
        Assert.True(failed.Disposed);
        Assert.DoesNotContain(_graph.ListEntities("symbol"), symbol => symbol.Name == "Kelvin");

        var available = new FixtureParser();
        _service.PythonSourceForTests = _ => available;
        _service.Sync(_request);
        Assert.Single(available.Reads);
        Assert.Contains("python-3.15.1", Symbol("Kelvin").MetadataJson);
    }

    [Fact]
    public void EditedPythonUsesTheExactScanFingerprintBeforeParsing()
    {
        Write("model.py", "class Board:\n    async def Kelvin(self): pass\n");
        var first = new FixtureParser();
        _service.PythonSourceForTests = _ => first;
        _service.Sync(_request);
        string old = Symbol("Kelvin").Id;

        Write("model.py", "class Board:\n    async def next_symbol(self): pass\n");
        _beforePublish = () => Write("model.py", "class Board:\n    async def final_pass(self): pass\n");
        var capture = new FixtureParser();
        _service.PythonSourceForTests = _ => capture;
        Assert.Throws<IOException>(() => _service.Sync(_request));
        Assert.Empty(capture.Reads);
        Assert.Equal(old, Symbol("Kelvin").Id);

        _beforePublish = null;
        _service.PythonSourceForTests = _ => new FixtureParser();
        _service.Sync(_request);
        Assert.DoesNotContain(_graph.ListEntities("symbol"), symbol => symbol.Name == "Kelvin");
        Assert.Contains("Board.final_pass", Symbol("final_pass").MetadataJson);
    }

    public sealed class LocalPythonFixtureAttribute : FactAttribute
    {
        public LocalPythonFixtureAttribute()
        {
            if (Environment.GetEnvironmentVariable("PARUX_PYTHON_AST_TEST_EXE") is null ||
                Environment.GetEnvironmentVariable("PARUX_PYTHON_AST_TEST_WORKER") is null)
                Skip = "NOT RUN: exact reviewed Python AST fixture runtime and worker paths were not supplied.";
        }
    }

    [LocalPythonFixture]
    public void RealLocalPythonParserProjectsNewAndEditedFilesWithoutExecutingSource()
    {
        Write("model.py", "raise RuntimeError('must never be executed')\nclass Board:\n    async def Kelvin(self): pass\n");
        int starts = 0;
        _service.PythonSourceForTests = _ => { starts++; return OpenVerifiedLocalPipe(); };
        _service.Sync(_request);
        Assert.Contains("async def Board.Kelvin", Symbol("Kelvin").MetadataJson);
        Assert.DoesNotContain(_graph.ListEntities("symbol"), symbol => symbol.Name == "Kelvin");

        Write("model.py", "raise RuntimeError('must never be executed')\nclass Board:\n    async def newer(self): pass\n");
        _service.Sync(_request);
        Assert.Contains("async def Board.newer", Symbol("newer").MetadataJson);
        Assert.DoesNotContain(_graph.ListEntities("symbol"), symbol => symbol.Name == "Kelvin");

        _service.Sync(_request);
        Assert.Equal(2, starts);
    }

    internal static IPythonDeclarationSource OpenVerifiedLocalPipe()
    {
        string? python = Environment.GetEnvironmentVariable("PARUX_PYTHON_AST_TEST_EXE");
        string? worker = Environment.GetEnvironmentVariable("PARUX_PYTHON_AST_TEST_WORKER");
        if (string.IsNullOrEmpty(python) || string.IsNullOrEmpty(worker)
            || !Path.IsPathFullyQualified(python) || !Path.IsPathFullyQualified(worker))
            throw new InvalidOperationException("Set both explicitly verified Python AST test tooling paths.");
        return new LocalPythonFixture(python, worker);
    }

    private sealed class LocalPythonFixture : IPythonDeclarationSource
    {
        private readonly Process _child;
        private readonly PythonSyntaxSession _session;

        internal LocalPythonFixture(string python, string worker)
        {
            _child = Process.Start(PythonSyntaxProcess.CreateStartInfo(python, worker, Path.GetDirectoryName(worker)!))
                ?? throw new InvalidOperationException("Python parser fixture could not start.");
            _session = new PythonSyntaxSession(_child.StandardInput.BaseStream, _child.StandardOutput.BaseStream,
                expectedMinor: OperatingSystem.IsWindows() ? 15 : 12);
        }
        public bool IsAvailable => !_child.HasExited;
        public IReadOnlyList<PythonSyntaxProtocol.Declaration>? TryRead(byte[] bytes, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            return _session.ReadDeclarationsAsync(Encoding.UTF8.GetString(bytes), timeout.Token)
                .WaitAsync(timeout.Token).GetAwaiter().GetResult().Declarations;
        }
        public void Dispose()
        {
            try
            {
                _child.StandardInput.Close();
                if (!_child.WaitForExit(500)) _child.Kill(entireProcessTree: false);
            }
            finally { _child.Dispose(); }
        }
    }

    private sealed class FixtureParser : IPythonDeclarationSource
    {
        public bool Fail { get; init; }
        private bool _failed;
        public bool IsAvailable => !_failed && !Disposed;
        public bool Disposed { get; private set; }
        public List<string> Reads { get; } = [];
        public IReadOnlyList<PythonSyntaxProtocol.Declaration>? TryRead(byte[] bytes, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string source = Encoding.UTF8.GetString(bytes);
            Reads.Add(source);
            if (Fail) { _failed = true; return null; }
            string name = source.Contains("Kelvin", StringComparison.Ordinal) ? "Kelvin"
                : source.Contains("final_pass", StringComparison.Ordinal) ? "final_pass" : "next_symbol";
            return [new("class", "Board", "", 1, 2), new("async-function", name, "Board", 2, 2)];
        }
        public void Dispose() => Disposed = true;
    }

    private ContextEntityDto Symbol(string name) => Assert.Single(_graph.ListEntities("symbol"), item => item.Name == name);
    private void Write(string name, string body) => File.WriteAllText(Path.Combine(_repo, name), body);
    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _fixture.Delete(recursive: true); }
}
