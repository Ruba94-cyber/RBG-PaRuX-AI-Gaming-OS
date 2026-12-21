using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoReceiverNavigationTests
{
    [Fact]
    public void Generic_go_functions_have_exact_physical_lines_without_nested_or_opaque_locations()
    {
        var declarations = RepoIndexService.ExtractSymbols("generic.go",
        [
            "package fixture",
            "func Identity[T any](value T) T { return value }",
            "func Clone[",
            "    T, U interface { ~[]string | ~string },",
            "](value T) T { return value }",
            "const raw = `func Ghost[T any](value T) T { return value }`",
            "// func Stale[T any]() {}",
            "func Invalid[T]() {}",
            "func Unattached[T any]",
            "() {}",
            "func Ordinary() {}",
            "func (Codec) Read() {}"
        ]);
        Assert.Equal(new[]
        {
            ("Identity", "generic function Identity", 2),
            ("Clone", "generic function Clone", 3)
        }, declarations.Where(row => row.Signature.StartsWith("generic function ", StringComparison.Ordinal)));
        Assert.Contains(declarations, row => row.Name == "Ordinary" && row.LineNumber == 11);
        Assert.Contains(declarations, row => row.Name == "Codec.Read" && row.LineNumber == 12);
    }

    [Fact]
    public void Unchanged_go_epoch_backfills_generic_functions_at_exact_saved_locations()
    {
        using var sandbox = new TemporaryStore();
        string repo = sandbox.Repo, state = sandbox.State;
        const string relative = "generic.go";
        File.WriteAllText(Path.Combine(repo, relative), "package fixture\nfunc Ordinary() {}\nfunc Identity[T any](value T) T { return value }\n");
        File.WriteAllText(Path.Combine(repo, "other.cs"), "class Retained {}");
        var graph = new ContextGraphStore(state);
        var index = new RepoIndexService(graph) { GitHistoryEvidenceProviderForTest = _ =>
            new Dictionary<string, (int CommitCount, long LastCommitUnix)>() };
        var service = new SemanticIndexV2Service(state, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = repo });
        var request = new SemanticIndexSyncRequest { Aliases = ["fixture"], VerifyAllHashes = true };
        service.Sync(request);
        service.Sync(request);
        string file = Assert.Single(graph.ListEntities("file"), item => item.Name == relative).Id;
        string ordinary = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Ordinary").Id;
        var generic = graph.ListEntities("symbol").SingleOrDefault(item => item.Name == "Identity");
        if (generic is not null) Assert.True(graph.DeleteEntity(generic.Id));

        using var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString());
        sqlite.Open();
        using var sql = sqlite.CreateCommand();
        sql.CommandText = "UPDATE semantic_go_projection SET epoch=11 WHERE alias='fixture';";
        Assert.Equal(1, sql.ExecuteNonQuery());

        var observed = new List<string>();
        index.AfterFileProjectedForTest = observed.Add;
        var report = Assert.Single(service.Sync(request).Repositories);
        Assert.False(report.FullRebuild);
        Assert.Equal(0, report.ChangedFiles);
        Assert.Equal(new[] { relative }, observed);
        var key = SavedRepoSymbolSearchPolicy.RepositoryKey(repo)!;
        Assert.Equal(new SavedRepoSymbol("Identity", relative, 3),
            Assert.Single(graph.BrowseSavedSymbols(key, "Identity", default).Symbols));
        Assert.Contains(graph.ListEntities("file"), item => item.Id == file);
        Assert.Contains(graph.ListEntities("symbol"), item => item.Id == ordinary);
        observed.Clear();
        service.Sync(request);
        Assert.Empty(observed);
    }

    [Fact]
    public void Qualifies_exact_physical_declarations_without_losing_existing_names()
    {
        var declarations = RepoIndexService.ExtractSymbols("codec.go",
        [
            "package fixture",
            "type Decoder[T any] struct{}",
            "func (d *Decoder[T]) Read() {}",
            "func (Encoder) Read() {}",
            "func (",
            "    p Pair[A, B],",
            ") Decode() {}",
            "func Read() {}"
        ]);
        Assert.Contains(declarations, row => row.Name == "Read" && row.LineNumber == 3);
        Assert.Contains(declarations, row => row.Name == "Read" && row.LineNumber == 8);
        Assert.Equal(new[]
        {
            ("Decoder.Read", "receiver method Decoder.Read", 3),
            ("Encoder.Read", "receiver method Encoder.Read", 4),
            ("Pair.Decode", "receiver method Pair.Decode", 7)
        }, declarations.Where(row => row.Signature.StartsWith("receiver method ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Comments_strings_nested_code_and_case_collisions_do_not_claim_receiver_locations()
    {
        var declarations = RepoIndexService.ExtractSymbols("codec.go",
        [
            "package fixture",
            "/* old docs:",
            "func (Phantom) Run() {}",
            "*/",
            "const raw = `",
            "func (Ghost) Run() {}",
            "`",
            "func (Codec) Read() {}",
            "func (codec) read() {}",
            "func (Live) Run() {",
            "    nested := func(x Live) { _ = x }",
            "    _ = nested",
            "}",
            "var anonymous = func(x Live) func() { return nil }",
            "func (Live) // a newline here introduces an implicit semicolon",
            "Wrong() {}",
            "func (Qualified.Part) Bad() {}"
        ]);
        Assert.Equal(("Live.Run", "receiver method Live.Run", 10), Assert.Single(declarations,
            row => row.Signature.StartsWith("receiver method ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Canceled_or_incomplete_scans_never_supply_new_locations()
    {
        Assert.ThrowsAny<OperationCanceledException>(() =>
            RepoIndexService.ExtractSymbols("c.go", ["func (C) F() {}"], new CancellationToken(canceled: true)));
        Assert.DoesNotContain(RepoIndexService.ExtractSymbols("c.go", ["func (C) F() {}", "/* incomplete"]),
            row => row.Name == "C.F");
        Assert.DoesNotContain(RepoIndexService.ExtractSymbols("c.go", ["func (C) F() {"]),
            row => row.Name == "C.F");
    }

    [Fact]
    public void Named_generic_and_grouped_interfaces_expose_direct_methods_at_physical_locations()
    {
        var declarations = RepoIndexService.ExtractSymbols("adapter.go",
        [
            "package fixture",
            "type Decoder[T interface{ ~string | ~[]byte }] interface {",
            "    Read(input T) (T, error)",
            "    ReadOptional(callback func(interface{ Nested() int })) T",
            "    Embedded[T]",
            "    ~string |",
            "        ~[]byte",
            "}",
            "type (",
            "    Sink interface { Write([]byte) error; Flush() error }",
            "    Embedded[T any] interface { Close() }",
            ")",
            "type Alias = interface { NotAnIndependentType() }",
            "func (Codec) Read() {}"
        ]);

        Assert.Equal(new[]
        {
            ("Decoder.Read", "interface method Decoder.Read", 3),
            ("Decoder.ReadOptional", "interface method Decoder.ReadOptional", 4),
            ("Sink.Write", "interface method Sink.Write", 10),
            ("Sink.Flush", "interface method Sink.Flush", 10),
            ("Embedded.Close", "interface method Embedded.Close", 11)
        }, declarations.Where(row => row.Signature.StartsWith("interface method ", StringComparison.Ordinal)));
        Assert.Contains(("Codec.Read", "receiver method Codec.Read", 14), declarations);
    }

    [Fact]
    public void Ambiguous_interface_names_and_opaque_text_do_not_create_contract_locations()
    {
        var declarations = RepoIndexService.ExtractSymbols("adapter.go",
        [
            "package fixture",
            "const quoted = `type Fake interface { Ghost() }`",
            "/* type Old interface { Removed() } */",
            "type Reader interface { Audit() }",
            "type reader interface { audit() }",
            "const count = 2",
            "type Local interface { Own() }"
        ]);

        Assert.Equal(("Local.Own", "interface method Local.Own", 7), Assert.Single(declarations,
            row => row.Signature.StartsWith("interface method ", StringComparison.Ordinal)));
        Assert.DoesNotContain(RepoIndexService.ExtractSymbols("adapter.go",
            ["type Incomplete interface {", "Own()"]), row => row.Name == "Incomplete.Own");
    }

    [Fact]
    public void Named_struct_fields_resolve_on_their_physical_lines_without_embedding_or_nested_members()
    {
        var declarations = RepoIndexService.ExtractSymbols("packet.go",
        [
            "package fixture",
            "type Packet[T any] struct {",
            "    Heading,",
            "      Tail T",
            "    Payload *Record",
            "    Embedded[T]",
            "    external.Foreign",
            "    *Other",
            "    Meta struct { Hidden string }",
            "    _ string",
            "}",
            "type (",
            "    Headers struct { State map[string]int; Callback func() }",
            ")",
            "type Alias = struct { Hidden string }",
            "func demo() { type Local struct { Hidden string } }"
        ]);
        Assert.Equal(new[]
        {
            ("Packet.Heading", "struct field Packet.Heading", 3),
            ("Packet.Tail", "struct field Packet.Tail", 4),
            ("Packet.Payload", "struct field Packet.Payload", 5),
            ("Packet.Meta", "struct field Packet.Meta", 9),
            ("Headers.State", "struct field Headers.State", 13),
            ("Headers.Callback", "struct field Headers.Callback", 13)
        }, declarations.Where(row => row.Signature.StartsWith("struct field ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Slice_array_and_receive_fields_resolve_exact_owners_and_physical_name_lines()
    {
        var rows = RepoIndexService.ExtractSymbols("packet.go",
        [
            "package fixture",
            "type Packet[T any] struct {",
            "    Values []byte",
            "    Chips [32]Record",
            "    Traits [limits.Count][]*Record",
            "    Events <-chan Event",
            "    A,",
            "        B []<-chan Event",
            "    Embedded[T]",
            "    Generic[Foreign.Type]",
            "    Foreign.External",
            "    *Another[T]",
            """    Tagged[T] `json:"embedded"`""",
            "    Missing [10]",
            "    WithoutElement <-chan",
            "    SplitArrow < -chan Event",
            "    SplitLength [4",
            "        ]byte",
            "    _ []byte",
            "}",
            "type Batch struct { Values [Size]Record; Events <-chan Event }",
        ]);
        Assert.Equal(new[]
        {
            ("Packet.Values", "struct field Packet.Values", 3),
            ("Packet.Chips", "struct field Packet.Chips", 4),
            ("Packet.Traits", "struct field Packet.Traits", 5),
            ("Packet.Events", "struct field Packet.Events", 6),
            ("Packet.A", "struct field Packet.A", 7),
            ("Packet.B", "struct field Packet.B", 8),
            ("Batch.Values", "struct field Batch.Values", 21),
            ("Batch.Events", "struct field Batch.Events", 21)
        }, rows.Where(item => item.Signature.StartsWith("struct field ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Array_size_arithmetic_admits_only_complete_exact_go_fields()
    {
        var rows = RepoIndexService.ExtractSymbols("frame.go",
        [
            "package fixture",
            "type Frame[T any] struct {",
            "    Payload [limits.Count + 1]T",
            "    Segment,",
            "       Trailer [Size*2 - 3][]byte",
            "    Embedded[limits.Record]",
            "    Incomplete [Size+]Record",
            "    Split [Size +",
            "          1]Record",
            "    Literal [\"Size\"+1]Record",
            "    WithoutElement [Size+1]",
            "    OverBudget [1" + string.Concat(Enumerable.Repeat("+1", 16)) + "]Record",
            "    Good [Count/2%3]Record",
            "}"
        ]);
        Assert.Equal(new[]
        {
            ("Frame.Payload", "struct field Frame.Payload", 3),
            ("Frame.Segment", "struct field Frame.Segment", 4),
            ("Frame.Trailer", "struct field Frame.Trailer", 5),
            ("Frame.Good", "struct field Frame.Good", 13)
        }, rows.Where(row => row.Signature.StartsWith("struct field ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Grouped_go_constants_use_only_direct_names_at_their_physical_lines()
    {
        var rows = RepoIndexService.ExtractSymbols("codes.go",
        [
            "package fixture",
            "const raw = `const (Fake = 1)`",
            "const (",
            "    NoPrior",
            "    Start = iota",
            "    Middle",
            "    Multi,",
            "        Last limits.Code = 2, 3",
            "    Wrapped = uint32(",
            "        ExpressionOnly)",
            "    Folded = 1; folded = 2",
            "    _ = 9",
            "    LastGood",
            "    BadPrefix unknown",
            "    NoValue =",
            ")",
            "func inside() { const (Local = 5; AfterLocal) }",
            "const (AnotherGood = 1; AnotherImplicit)",
            "const Collision = 1",
            "const (collision = 2)",
        ]);
        Assert.Equal(new[]
        {
            ("const raw", "const raw", 2),
            ("const Start", "const Start", 5),
            ("const Middle", "const Middle", 6),
            ("const Multi", "const Multi", 7),
            ("const Last", "const Last", 8),
            ("const Wrapped", "const Wrapped", 9),
            ("const LastGood", "const LastGood", 13),
            ("const AnotherGood", "const AnotherGood", 18),
            ("const AnotherImplicit", "const AnotherImplicit", 18)
        }, rows.Where(row => row.Name.StartsWith("const ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Unchanged_go_epoch_backfills_and_cleanly_withdraws_grouped_constant_navigation()
    {
        using var sandbox = new TemporaryStore();
        string repo = sandbox.Repo, state = sandbox.State;
        const string relative = "codes.go";
        string path = Path.Combine(repo, relative);
        File.WriteAllText(path, "package fixture\ntype Codec struct{}\nconst (\n    Started = iota\n    Stopped\n)\n");
        File.WriteAllText(Path.Combine(repo, "other.cs"), "class Retained {}");
        var graph = new ContextGraphStore(state);
        var index = new RepoIndexService(graph) { GitHistoryEvidenceProviderForTest = _ =>
            new Dictionary<string, (int CommitCount, long LastCommitUnix)>() };
        var service = new SemanticIndexV2Service(state, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = repo });
        var request = new SemanticIndexSyncRequest { Aliases = ["fixture"], VerifyAllHashes = true };
        service.Sync(request);
        service.Sync(request);
        string file = Assert.Single(graph.ListEntities("file"), item => item.Name == relative).Id;
        string codec = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Codec").Id;
        var note = graph.CreateEntity(new CreateContextEntityRequest
            { EntityType = "note", Name = "Reviewed declaration", Source = "owner" });
        var relation = graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = note.Id, ToEntityId = codec, RelationType = "USES", Source = "owner" });
        foreach (var row in graph.ListEntities("symbol").Where(item => item.Name.StartsWith("const ", StringComparison.Ordinal)))
            Assert.True(graph.DeleteEntity(row.Id));
        using (var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
        {
            sqlite.Open();
            using var command = sqlite.CreateCommand();
            command.CommandText = "UPDATE semantic_go_projection SET epoch=5 WHERE alias='fixture';";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        string graphDb = Path.Combine(state, "context-graph.db");
        var key = SavedRepoSymbolSearchPolicy.RepositoryKey(repo)!;
        SavedRepoSymbolSearchResult Read(string name) =>
            SavedRepoSymbolReader.Read(graphDb, key, name, default, relative, filterFile: true);
        var observed = new List<string>();
        index.AfterFileProjectedForTest = observed.Add;
        var reopened = new SemanticIndexV2Service(state, index);
        var refresh = Assert.Single(reopened.Sync(request).Repositories);
        Assert.False(refresh.FullRebuild);
        Assert.Equal(0, refresh.ChangedFiles);
        Assert.Equal(new[] { relative }, observed);
        Assert.Equal(new SavedRepoSymbol("const Started", relative, 4), Assert.Single(Read("Started").Symbols));
        Assert.Equal(new SavedRepoSymbol("const Stopped", relative, 5), Assert.Single(Read("Stopped").Symbols));
        Assert.Contains(graph.ListEntities("file"), item => item.Id == file);
        Assert.Contains(graph.ListEntities("symbol"), item => item.Id == codec);
        Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, item => item.Id == relation.Id);
        observed.Clear();
        reopened.Sync(request);
        Assert.Empty(observed);

        File.WriteAllText(path, "package fixture\ntype Codec struct{}\nconst (\n    Started = iota\n    StartedAgain\n)\n");
        Assert.Equal(1, Assert.Single(reopened.Sync(request).Repositories).ChangedFiles);
        Assert.Empty(Read("Stopped").Symbols);
        Assert.Equal(new SavedRepoSymbol("const StartedAgain", relative, 5), Assert.Single(Read("StartedAgain").Symbols));
    }

    [Fact]
    public void Standalone_go_constants_backfill_unchanged_files_without_replacing_saved_symbols()
    {
        using var sandbox = new TemporaryStore();
        string repo = sandbox.Repo, state = sandbox.State;
        const string relative = "codes.go";
        string path = Path.Combine(repo, relative);
        File.WriteAllText(path, "package fixture\ntype Codec struct{}\nconst Started,\n    Stopped units.Code = 2, 3\nconst Folded = 4\nconst folded = 5\nconst Missing\nconst _ = 1\nfunc nested() { const Local = 7 }\n");
        File.WriteAllText(Path.Combine(repo, "other.cs"), "class Retained {}");
        var graph = new ContextGraphStore(state);
        var index = new RepoIndexService(graph) { GitHistoryEvidenceProviderForTest = _ =>
            new Dictionary<string, (int CommitCount, long LastCommitUnix)>() };
        var service = new SemanticIndexV2Service(state, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = repo });
        var request = new SemanticIndexSyncRequest { Aliases = ["fixture"], VerifyAllHashes = true };
        service.Sync(request);
        service.Sync(request);
        string file = Assert.Single(graph.ListEntities("file"), item => item.Name == relative).Id;
        string codec = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Codec").Id;
        var note = graph.CreateEntity(new CreateContextEntityRequest
            { EntityType = "note", Name = "Reviewed declaration", Source = "owner" });
        var relation = graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = note.Id, ToEntityId = codec, RelationType = "USES", Source = "owner" });
        foreach (var row in graph.ListEntities("symbol").Where(item => item.Name.StartsWith("const ", StringComparison.Ordinal)))
            Assert.True(graph.DeleteEntity(row.Id));
        using (var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
        {
            sqlite.Open();
            using var command = sqlite.CreateCommand();
            command.CommandText = "UPDATE semantic_go_projection SET epoch=6 WHERE alias='fixture';";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        string graphDb = Path.Combine(state, "context-graph.db");
        var key = SavedRepoSymbolSearchPolicy.RepositoryKey(repo)!;
        SavedRepoSymbolSearchResult Read(string name) =>
            SavedRepoSymbolReader.Read(graphDb, key, name, default, relative, filterFile: true);
        var observed = new List<string>();
        index.AfterFileProjectedForTest = observed.Add;
        var reopened = new SemanticIndexV2Service(state, index);
        var refresh = Assert.Single(reopened.Sync(request).Repositories);
        Assert.False(refresh.FullRebuild);
        Assert.Equal(0, refresh.ChangedFiles);
        Assert.Equal(new[] { relative }, observed);
        Assert.Equal(new SavedRepoSymbol("const Started", relative, 3), Assert.Single(Read("Started").Symbols));
        Assert.Equal(new SavedRepoSymbol("const Stopped", relative, 4), Assert.Single(Read("Stopped").Symbols));
        foreach (string refused in new[] { "Folded", "Missing", "_", "Local" })
            Assert.Empty(Read(refused).Symbols);
        Assert.Contains(graph.ListEntities("file"), item => item.Id == file);
        Assert.Contains(graph.ListEntities("symbol"), item => item.Id == codec);
        Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, item => item.Id == relation.Id);
        observed.Clear();
        reopened.Sync(request);
        Assert.Empty(observed);

        File.WriteAllText(path, "package fixture\ntype Codec struct{}\nconst StartedAgain = 3\n");
        Assert.Equal(1, Assert.Single(reopened.Sync(request).Repositories).ChangedFiles);
        Assert.Empty(Read("Stopped").Symbols);
        Assert.Equal(new SavedRepoSymbol("const StartedAgain", relative, 3), Assert.Single(Read("StartedAgain").Symbols));
    }

    [Fact]
    public void Package_go_variables_use_only_direct_names_at_their_physical_lines()
    {
        var rows = RepoIndexService.ExtractSymbols("counters.go",
        [
            "package fixture",
            "var Count int",
            "var State = defaultState()",
            "var First,",
            "    Last *units.Counter",
            "var (",
            "    Queue []*units.Counter",
            "    Raw = `var Fake = 9`",
            "    Handler = func() { var Hidden int }",
            "    _, Visible = 0, 1",
            "    Naked",
            "    BadType units.",
            "    NoValue = ;",
            "    Collision int; collision int",
            "    Wrapped = load(",
            "        ExpressionOnly)",
            "    LastGood = map[string]int{}",
            ")",
            "func inside() { var Local = 5 }",
            "var Exhausted",
            "var Enabled = Count == 2",
        ]);
        Assert.Equal(new[]
        {
            ("var Count", "var Count", 2),
            ("var State", "var State", 3),
            ("var First", "var First", 4),
            ("var Last", "var Last", 5),
            ("var Queue", "var Queue", 7),
            ("var Raw", "var Raw", 8),
            ("var Handler", "var Handler", 9),
            ("var Visible", "var Visible", 10),
            ("var Wrapped", "var Wrapped", 15),
            ("var LastGood", "var LastGood", 17),
            ("var Enabled", "var Enabled", 21)
        }, rows.Where(row => row.Name.StartsWith("var ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Package_go_composite_variables_keep_exact_names_without_projecting_type_operands()
    {
        var rows = GoReceiverDeclarationIndex.Read(
        [
            "package fixture",
            "var Pending map[string][]*units.Counter",
            "var Signals <-chan units.Event",
            "var Dispatch chan<- [limits.Count+1]units.Event",
            "var (",
            "    Before,",
            "    After [2][3]int",
            "    Scratch map[[2]int]chan *units.Event = nil",
            "    WrongMap map[string]",
            "    WrongChannel <-map[string]int",
            "    WrongArray [limits.Count+]int",
            "    Trailing map[string]int extra",
            "    Good int",
            ")",
            "func inside() { var Hidden map[string]int }",
        ], default);
        Assert.Equal(new[]
        {
            ("var Pending", "var Pending", 2),
            ("var Signals", "var Signals", 3),
            ("var Dispatch", "var Dispatch", 4),
            ("var Before", "var Before", 6),
            ("var After", "var After", 7),
            ("var Scratch", "var Scratch", 8),
            ("var Good", "var Good", 13),
        }, rows);
    }

    [Fact]
    public void Package_go_generic_variables_use_only_exact_declaration_name_lines()
    {
        var rows = GoReceiverDeclarationIndex.Read(
        [
            "package fixture",
            "var Store pkg.Map[string, *Object]",
            "var Array []pkg.Box[pkg.Item[uint64]]",
            "var (",
            "    Before,",
            "    After chan<- pkg.Box[int,] = nil",
            "    Other int",
            "    Empty pkg.Box[]",
            "    Double pkg.Box[int][byte]",
            "    Extra pkg.Box[int extra]",
            "    Commas pkg.Box[int,,byte]",
            "    TooMany Box[" + string.Join(",", Enumerable.Repeat("int", 17)) + "]",
            "    TooDeep " + string.Concat(Enumerable.Repeat("Box[", 18)) + "int" + new string(']', 18),
            ")",
            "func inside() { var Hidden pkg.Box[int] }",
        ], default);
        Assert.Equal(new[]
        {
            ("var Store", "var Store", 2),
            ("var Array", "var Array", 3),
            ("var Before", "var Before", 5),
            ("var After", "var After", 6),
            ("var Other", "var Other", 7),
        }, rows);
    }

    [Fact]
    public void Package_go_parenthesized_written_types_retain_exact_name_lines()
    {
        var rows = GoReceiverDeclarationIndex.Read(
        [
            "package fixture",
            "var Simple (int)",
            "var Composite (*(chan<- (map[string]Box[(int)])))",
            "var (",
            "    Grouped (Box[int]) = Box[int]{}",
            "    Empty ()",
            "    Expression (int + 1)",
            "    Next int",
            "    Deep " + new string('(', 17) + "int" + new string(')', 17),
            ")",
            "func inside() { var Hidden (int) }",
        ], default);
        Assert.Equal(new[]
        {
            ("var Simple", "var Simple", 2),
            ("var Composite", "var Composite", 3),
            ("var Grouped", "var Grouped", 5),
            ("var Next", "var Next", 8),
        }, rows);
    }

    [Fact]
    public void Unchanged_go_variable_epoch_backfills_and_withdraws_only_exact_saved_locations()
    {
        using var sandbox = new TemporaryStore();
        string repo = sandbox.Repo, state = sandbox.State;
        const string relative = "counters.go";
        string path = Path.Combine(repo, relative);
        File.WriteAllText(path, "package fixture\ntype Codec struct{}\nvar PublicCount int\nvar (\n    Current = defaultCount()\n    Sends chan<- [2]int\n    Generic pkg.Box[int]\n    Parens (pkg.Box[int])\n)\n");
        File.WriteAllText(Path.Combine(repo, "other.cs"), "class Retained {}");
        var graph = new ContextGraphStore(state);
        var index = new RepoIndexService(graph) { GitHistoryEvidenceProviderForTest = _ =>
            new Dictionary<string, (int CommitCount, long LastCommitUnix)>() };
        var service = new SemanticIndexV2Service(state, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = repo });
        var request = new SemanticIndexSyncRequest { Aliases = ["fixture"], VerifyAllHashes = true };
        service.Sync(request);
        service.Sync(request);
        string file = Assert.Single(graph.ListEntities("file"), item => item.Name == relative).Id;
        string codec = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Codec").Id;
        string existing = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "var PublicCount").Id;
        var note = graph.CreateEntity(new CreateContextEntityRequest
            { EntityType = "note", Name = "Reviewed declaration", Source = "owner" });
        var relation = graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = note.Id, ToEntityId = codec, RelationType = "USES", Source = "owner" });
        Assert.True(graph.DeleteEntity(Assert.Single(graph.ListEntities("symbol"), item => item.Name == "var Sends").Id));
        Assert.True(graph.DeleteEntity(Assert.Single(graph.ListEntities("symbol"), item => item.Name == "var Generic").Id));
        Assert.True(graph.DeleteEntity(Assert.Single(graph.ListEntities("symbol"), item => item.Name == "var Parens").Id));
        using (var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
        {
            sqlite.Open();
            using var command = sqlite.CreateCommand();
            command.CommandText = "UPDATE semantic_go_projection SET epoch=10 WHERE alias='fixture';";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        string graphDb = Path.Combine(state, "context-graph.db");
        var key = SavedRepoSymbolSearchPolicy.RepositoryKey(repo)!;
        SavedRepoSymbolSearchResult Read(string name) =>
            SavedRepoSymbolReader.Read(graphDb, key, name, default, relative, filterFile: true);
        var observed = new List<string>();
        index.AfterFileProjectedForTest = observed.Add;
        var reopened = new SemanticIndexV2Service(state, index);
        var refresh = Assert.Single(reopened.Sync(request).Repositories);
        Assert.False(refresh.FullRebuild);
        Assert.Equal(0, refresh.ChangedFiles);
        Assert.Equal(new[] { relative }, observed);
        Assert.Equal(new SavedRepoSymbol("var PublicCount", relative, 3), Assert.Single(Read("PublicCount").Symbols));
        Assert.Equal(new SavedRepoSymbol("var Current", relative, 5), Assert.Single(Read("Current").Symbols));
        Assert.Equal(new SavedRepoSymbol("var Sends", relative, 6), Assert.Single(Read("Sends").Symbols));
        Assert.Equal(new SavedRepoSymbol("var Generic", relative, 7), Assert.Single(Read("Generic").Symbols));
        Assert.Equal(new SavedRepoSymbol("var Parens", relative, 8), Assert.Single(Read("Parens").Symbols));
        Assert.Contains(graph.ListEntities("file"), item => item.Id == file);
        Assert.Contains(graph.ListEntities("symbol"), item => item.Id == codec);
        Assert.Contains(graph.ListEntities("symbol"), item => item.Id == existing);
        Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, item => item.Id == relation.Id);
        observed.Clear();
        reopened.Sync(request);
        Assert.Empty(observed);

        File.WriteAllText(path, "package fixture\ntype Codec struct{}\nvar PublicCount int\nvar Updated = 1\n");
        Assert.Equal(1, Assert.Single(reopened.Sync(request).Repositories).ChangedFiles);
        Assert.Empty(Read("Current").Symbols);
        Assert.Empty(Read("Sends").Symbols);
        Assert.Empty(Read("Generic").Symbols);
        Assert.Empty(Read("Parens").Symbols);
        Assert.Equal(new SavedRepoSymbol("var Updated", relative, 4), Assert.Single(Read("Updated").Symbols));
    }

    [Fact]
    public void Go_storage_field_epoch_appends_and_later_edit_withdraws_only_exact_declarations()
    {
        using var sandbox = new TemporaryStore();
        string repo = sandbox.Repo, state = sandbox.State;
        const string relative = "codec.go";
        string path = Path.Combine(repo, relative);
        File.WriteAllText(path, "package fixture\ntype Codec struct {\n    Stamp int\n    Stream <-chan Event\n    Pending []Event\n    Batch [limits.Count+1]Event\n}\n");
        File.WriteAllText(Path.Combine(repo, "other.cs"), "class Retained {}");
        var graph = new ContextGraphStore(state);
        var index = new RepoIndexService(graph) { GitHistoryEvidenceProviderForTest = _ =>
            new Dictionary<string, (int CommitCount, long LastCommitUnix)>() };
        var service = new SemanticIndexV2Service(state, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = repo });
        var request = new SemanticIndexSyncRequest { Aliases = ["fixture"], VerifyAllHashes = true };
        service.Sync(request);
        service.Sync(request);
        string file = Assert.Single(graph.ListEntities("file"), item => item.Name == relative).Id;
        string stamp = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Codec.Stamp").Id;
        string other = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Retained").Id;
        var note = graph.CreateEntity(new CreateContextEntityRequest
            { EntityType = "note", Name = "Reviewed fixture", Source = "owner" });
        var link = graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = note.Id, ToEntityId = stamp, RelationType = "USES", Source = "owner" });
        foreach (var row in graph.ListEntities("symbol").Where(item => item.Name is "Codec.Stream" or "Codec.Pending" or "Codec.Batch"))
            Assert.True(graph.DeleteEntity(row.Id));
        using (var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
        {
            sqlite.Open();
            using var command = sqlite.CreateCommand();
            command.CommandText = "UPDATE semantic_go_projection SET epoch=4 WHERE alias='fixture';";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var observed = new List<string>();
        index.AfterFileProjectedForTest = observed.Add;
        var reopened = new SemanticIndexV2Service(state, index);
        var refresh = Assert.Single(reopened.Sync(request).Repositories);
        Assert.False(refresh.FullRebuild);
        Assert.Equal(0, refresh.ChangedFiles);
        Assert.Equal(new[] { relative }, observed);
        var repoKey = SavedRepoSymbolSearchPolicy.RepositoryKey(repo)!;
        SavedRepoSymbolSearchResult Read(string name) => SavedRepoSymbolReader.Read(
            Path.Combine(state, "context-graph.db"), repoKey, name, default, relative, filterFile: true);
        Assert.Equal(new SavedRepoSymbol("Codec.Stream", relative, 4), Assert.Single(Read("Codec.Stream").Symbols));
        Assert.Equal(new SavedRepoSymbol("Codec.Pending", relative, 5), Assert.Single(Read("Codec.Pending").Symbols));
        Assert.Equal(new SavedRepoSymbol("Codec.Batch", relative, 6), Assert.Single(Read("Codec.Batch").Symbols));
        Assert.Equal(file, Assert.Single(graph.ListEntities("file"), item => item.Name == relative).Id);
        Assert.Equal(stamp, Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Codec.Stamp").Id);
        Assert.Equal(other, Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Retained").Id);
        Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, relation => relation.Id == link.Id);
        observed.Clear();
        reopened.Sync(request);
        Assert.Empty(observed);

        File.WriteAllText(path, "package fixture\ntype Codec struct {\n    Stamp int\n    Embedded[Event]\n    Pending []Event\n    Batch [limits.Count+]Event\n}\n");
        var edit = Assert.Single(reopened.Sync(request).Repositories);
        Assert.False(edit.FullRebuild);
        Assert.Equal(1, edit.ChangedFiles);
        Assert.Empty(Read("Codec.Stream").Symbols);
        Assert.Empty(Read("Codec.Embedded").Symbols);
        Assert.Empty(Read("Codec.Batch").Symbols);
        Assert.Equal(new SavedRepoSymbol("Codec.Pending", relative, 5), Assert.Single(Read("Codec.Pending").Symbols));
    }

    [Fact]
    public void Conflicting_field_names_and_opaque_text_do_not_claim_saved_locations()
    {
        var declarations = RepoIndexService.ExtractSymbols("packet.go",
        [
            "package fixture",
            "const raw = `type Fake struct { Hidden string }`",
            "type Packet struct { State, state int; Real int }",
            "/* type Old struct { Hidden string } */",
            "type Inert interface { Existing() }"
        ]);
        Assert.Equal(("Packet.Real", "struct field Packet.Real", 3), Assert.Single(declarations,
            row => row.Signature.StartsWith("struct field ", StringComparison.Ordinal)));
        Assert.Contains(("Inert.Existing", "interface method Inert.Existing", 5), declarations);
    }

    [Fact]
    public void Unchanged_go_epoch_refresh_appends_exact_saved_navigation_and_keeps_old_ids()
    {
        using var sandbox = new TemporaryStore();
        string repo = sandbox.Repo, state = sandbox.State;
        const string relative = "codec.go";
        string text = "package fixture\ntype Codec struct{ Field int }\nfunc (Codec) Read() {}\ntype Source interface { Read() }\n";
        File.WriteAllText(Path.Combine(repo, relative), text);
        File.WriteAllText(Path.Combine(repo, "other.cs"), "class Retained {}");
        var graph = new ContextGraphStore(state);
        var index = new RepoIndexService(graph) { GitHistoryEvidenceProviderForTest = _ =>
            new Dictionary<string, (int CommitCount, long LastCommitUnix)>() };
        var service = new SemanticIndexV2Service(state, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = repo });
        var request = new SemanticIndexSyncRequest { Aliases = ["fixture"], VerifyAllHashes = true };
        service.Sync(request);
        service.Sync(request);
        string bare = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Read").Id;
        string file = Assert.Single(graph.ListEntities("file"), item => item.Name == relative).Id;
        string other = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Retained").Id;
        var note = graph.CreateEntity(new CreateContextEntityRequest
            { EntityType = "note", Name = "Reviewed fixture", Source = "owner" });
        var link = graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = note.Id, ToEntityId = bare, RelationType = "USES", Source = "owner" });
        string receiver = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Codec.Read").Id;
        if (graph.ListEntities("symbol").SingleOrDefault(item => item.Name == "Source.Read") is { } projected)
            Assert.True(graph.DeleteEntity(projected.Id));

        if (graph.ListEntities("symbol").SingleOrDefault(item => item.Name == "Codec.Field") is { } field)
            Assert.True(graph.DeleteEntity(field.Id));

        using (var sql = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
        {
            sql.Open();
            using var command = sql.CreateCommand();
            command.CommandText = "UPDATE semantic_go_projection SET epoch=2 WHERE alias='fixture';";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var observed = new List<string>();
        index.AfterFileProjectedForTest = observed.Add;
        var reopened = new SemanticIndexV2Service(state, index);
        var result = Assert.Single(reopened.Sync(request).Repositories);
        Assert.False(result.FullRebuild);
        Assert.Equal(0, result.ChangedFiles);
        Assert.Equal(new[] { relative }, observed);
        Assert.Equal(bare, Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Read").Id);
        Assert.Equal(file, Assert.Single(graph.ListEntities("file"), item => item.Name == relative).Id);
        Assert.Equal(other, Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Retained").Id);
        Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, relation => relation.Id == link.Id);
        Assert.Equal(receiver, Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Codec.Read").Id);
        var response = SavedRepoSymbolReader.Read(Path.Combine(state, "context-graph.db"),
            SavedRepoSymbolSearchPolicy.RepositoryKey(repo)!, "Source.Read", default, relative, filterFile: true);
        Assert.Equal(new SavedRepoSymbol("Source.Read", relative, 4), Assert.Single(response.Symbols));

        var fieldResponse = SavedRepoSymbolReader.Read(Path.Combine(state, "context-graph.db"),
            SavedRepoSymbolSearchPolicy.RepositoryKey(repo)!, "Codec.Field", default, relative, filterFile: true);
        Assert.Equal(new SavedRepoSymbol("Codec.Field", relative, 2), Assert.Single(fieldResponse.Symbols));

        observed.Clear();
        reopened.Sync(request);
        Assert.Empty(observed);
        Assert.Equal(text, File.ReadAllText(Path.Combine(repo, relative)));
    }

    [Fact]
    public void Grouped_go_owners_preserve_exact_physical_lines_for_supported_direct_types()
    {
        var declarations = RepoIndexService.ExtractSymbols("group.go",
        [
            "package fixture",
            "type (",
            "    Decoder interface { Parse() int }",
            "    Record[T any] struct { Value T }",
            "    Qualified = io.Reader",
            "    Buffer [8]byte",
            "    Table map[string][]int",
            "    Counter uint64",
            "    _ int",
            "    // Comment struct {}",
            ")",
            "const raw = `type ( Fake int )`",
            "func local() { type ( Nested int ) }",
            "type Ordinary struct {}"
        ]);
        Assert.Equal(new[]
        {
            ("Decoder", "grouped type Decoder", 3),
            ("Record", "grouped type Record", 4),
            ("Qualified", "grouped type Qualified", 5),
            ("Buffer", "grouped type Buffer", 6),
            ("Table", "grouped type Table", 7),
            ("Counter", "grouped type Counter", 8)
        }, declarations.Where(row => row.Signature.StartsWith("grouped type ", StringComparison.Ordinal)));
        Assert.Contains(("Decoder.Parse", "interface method Decoder.Parse", 3), declarations);
        Assert.Contains(("Record.Value", "struct field Record.Value", 4), declarations);
        Assert.Contains(declarations, row => row.Name == "Ordinary" && row.LineNumber == 14);
    }

    [Fact]
    public void Grouped_go_owners_do_not_promote_ambiguous_malformed_or_nested_locations()
    {
        var declarations = RepoIndexService.ExtractSymbols("group.go",
        [
            "package fixture",
            "type Again struct {}",
            "type (",
            "    Again int",
            "    Shared = io.Reader",
            "    shared string",
            "    BadPrefix int extra",
            "    BadAlias == int",
            "    Bare",
            "    Unsure",
            "       struct {}",
            "    Missing type;",
            "    Real struct { Field struct { Nested int } }",
            ")",
            "type (Unique uint; UniqueAgain []int)"
        ]);
        Assert.Equal(new[] { "Real", "Unique", "UniqueAgain" }, declarations
            .Where(row => row.Signature.StartsWith("grouped type ", StringComparison.Ordinal)).Select(row => row.Name));
        Assert.DoesNotContain(RepoIndexService.ExtractSymbols("group.go", ["type (", "Broken struct {", "Field int", ")"]),
            row => row.Signature.StartsWith("grouped type ", StringComparison.Ordinal));
        Assert.ThrowsAny<OperationCanceledException>(() => RepoIndexService.ExtractSymbols("group.go",
            ["type ( Found int )"], new CancellationToken(canceled: true)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Saved_go_owner_locations_are_available_cold_and_after_Go_only_append_refresh(bool warm)
    {
        using var sandbox = new TemporaryStore();
        string repo = sandbox.Repo, state = sandbox.State;
        const string relative = "codec.go";
        string full = Path.Combine(repo, relative);
        File.WriteAllText(full, "package fixture\ntype Existing struct {}\ntype (\n    Decoder interface {\n        Parse() int\n    }\n    ReadHandle = io.Reader\n)\n");
        File.WriteAllText(Path.Combine(repo, "other.cs"), "class Retained {}");
        var graph = new ContextGraphStore(state);
        var index = new RepoIndexService(graph) { GitHistoryEvidenceProviderForTest = _ =>
            new Dictionary<string, (int CommitCount, long LastCommitUnix)>() };
        var service = new SemanticIndexV2Service(state, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = repo });
        var request = new SemanticIndexSyncRequest { Aliases = ["fixture"], VerifyAllHashes = true };
        service.Sync(request);
        if (warm) service.Sync(request);

        string Node(string name) => Assert.Single(graph.ListEntities("symbol"), item => item.Name == name).Id;
        string file = Assert.Single(graph.ListEntities("file"), item => item.Name == relative).Id;
        string existing = Node("Existing"), member = Node("Decoder.Parse"), other = Node("Retained");
        var note = graph.CreateEntity(new CreateContextEntityRequest
            { EntityType = "note", Name = "Reviewed member", Source = "owner" });
        var link = graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = note.Id, ToEntityId = member, RelationType = "USES", Source = "owner" });
        var containment = Assert.Single(graph.GetNeighborhood(file)!.OutgoingRelations, relation => relation.ToEntityId == member);
        if (warm)
        {
            // Remove only the two new projections to model a pre-epoch database.
            foreach (var row in graph.ListEntities("symbol").Where(row => row.Name is "Decoder" or "ReadHandle"))
                Assert.True(graph.DeleteEntity(row.Id));
            using (var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
            {
                sqlite.Open();
                using var command = sqlite.CreateCommand();
                command.CommandText = "UPDATE semantic_go_projection SET epoch=12 WHERE alias='fixture';";
                Assert.True(command.ExecuteNonQuery() == 1, "The fixture must have a current persisted Go marker before downgrade.");
            }

            var observed = new List<string>();
            index.AfterFileProjectedForTest = observed.Add;
            service = new SemanticIndexV2Service(state, index);
            var refresh = Assert.Single(service.Sync(request).Repositories);
            Assert.False(refresh.FullRebuild);
            Assert.Equal(0, refresh.ChangedFiles);
            Assert.Equal(new[] { relative }, observed);
            observed.Clear();
            service.Sync(request);
            Assert.Empty(observed);
        }

        string graphDb = Path.Combine(state, "context-graph.db");
        var key = SavedRepoSymbolSearchPolicy.RepositoryKey(repo)!;
        SavedRepoSymbolSearchResult Read(string name) =>
            SavedRepoSymbolReader.Read(graphDb, key, name, default, relative, filterFile: true);
        Assert.Contains(new SavedRepoSymbol("Decoder", relative, 4), Read("Decoder").Symbols);
        Assert.Equal(new SavedRepoSymbol("ReadHandle", relative, 7), Assert.Single(Read("ReadHandle").Symbols));
        var window = SavedRepoSymbolReader.Read(graphDb, key, "", default, relative, startLine: 4);
        Assert.True(SavedRepoSymbolSearchPolicy.ConfirmsLineWindow(window, key, relative, 4));
        Assert.Contains(new SavedRepoSymbol("Decoder", relative, 4), window.Symbols);
        Assert.Equal(file, Assert.Single(graph.ListEntities("file"), item => item.Name == relative).Id);
        Assert.Equal(existing, Node("Existing"));
        Assert.Equal(member, Node("Decoder.Parse"));
        Assert.Equal(other, Node("Retained"));
        Assert.Contains(graph.GetNeighborhood(file)!.OutgoingRelations, item => item.Id == containment.Id);
        Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, item => item.Id == link.Id);

        File.WriteAllText(full, "package fixture\ntype Existing struct {}\ntype (\n    Decoder interface {\n        Parse() int\n    }\n    HandleV2 = io.Reader\n)\n");
        Assert.True(Assert.Single(service.Sync(request).Repositories).ChangedFiles == 1,
            "The exact rename must withdraw the prior saved owner.");
        Assert.Empty(Read("ReadHandle").Symbols);
        Assert.Equal(new SavedRepoSymbol("HandleV2", relative, 7), Assert.Single(Read("HandleV2").Symbols));
    }

    private sealed class TemporaryStore : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-go-symbol-");
        public string Repo => _root.CreateSubdirectory("repo").FullName;
        public string State => _root.CreateSubdirectory("state").FullName;

        public void Dispose()
        {
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, "context-graph.db"));
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, "semantic-index-v2.db"));
            _root.Delete(recursive: true);
        }
    }
}
