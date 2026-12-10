using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace PaRuX.Intelligence;

public enum CodeIntelligenceNodeKind
{
    File = 0,
    Namespace = 1,
    Type = 2,
    Method = 3,
    Property = 4,
    Field = 5
}

public enum CodeIntelligenceEdgeKind
{
    Contains = 0,
    Calls = 1,
    Imports = 2,
    References = 3,
    Tests = 4
}

public sealed record CodeIntelligenceNode(
    string Id,
    CodeIntelligenceNodeKind Kind,
    string Name,
    string FullyQualifiedName,
    string RelativePath,
    int StartLine,
    int EndLine);

public sealed record CodeIntelligenceEdge(
    string FromId,
    string ToId,
    CodeIntelligenceEdgeKind Kind,
    double Confidence = 1.0);

/// <summary>One Roslyn-bound use, not a declaration location. Coordinates are physical,
/// one-based UTF-16 line/column values in the analyzed source snapshot.</summary>
public sealed record CodeIntelligenceUseSite(
    string FromId, string ToId, CodeIntelligenceEdgeKind Kind, string RelativePath, int Line, int Column);

public sealed class CSharpCodeIntelligenceGraph
{
    public List<CodeIntelligenceNode> Nodes { get; set; } = new();
    public List<CodeIntelligenceEdge> Edges { get; set; } = new();
    public List<CodeIntelligenceUseSite> UseSites { get; set; } = new();
    public bool UseSitesTruncated { get; set; }
    public int ErrorDiagnosticCount { get; set; }
    public int WarningDiagnosticCount { get; set; }
    public DateTime IndexedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Roslyn-backed C# repository intelligence. Calls and references are accepted only when Roslyn can
/// resolve a semantic symbol inside the indexed compilation. Missing external project references may
/// reduce graph coverage but never create a fabricated edge. The graph is storage-neutral and safe
/// to feed into context ranking, project knowledge, or a future cross-language graph.
/// </summary>
public sealed class CSharpCodeIntelligenceService
{
    internal const int MaximumUseSites = 4096;
    private static readonly HashSet<string> NoiseDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", "bin", "obj", "node_modules", "packages", ".parux-agents"
    };

    public async Task<CSharpCodeIntelligenceGraph> IndexRepositoryAsync(
        string repositoryRoot,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(repositoryRoot) || !Directory.Exists(repositoryRoot))
            throw new DirectoryNotFoundException("C# repository root does not exist.");

        string root = Path.GetFullPath(repositoryRoot);
        List<(string RelativePath, string Text)> sources = new();
        foreach (string file in EnumerateSourceFiles(root, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            try
            {
                // Check the ordinary path again just before opening. This rejects static
                // redirects and replacements observed between discovery and the read.
                if (!HasOrdinaryFilePath(file)) continue;
                sources.Add((relative, await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false)));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return AnalyzeSources(sources, cancellationToken);
    }

    public static IReadOnlyList<string> EnumerateSourceFiles(string repositoryRoot) =>
        EnumerateSourceFiles(repositoryRoot, CancellationToken.None);

    public static IReadOnlyList<string> EnumerateSourceFiles(
        string repositoryRoot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(repositoryRoot) || !Directory.Exists(repositoryRoot))
            return Array.Empty<string>();
        string root = Path.GetFullPath(repositoryRoot);
        if (!HasOrdinaryDirectoryChain(root)) return Array.Empty<string>();

        // Prune noise and links before descending, rather than recursing first and
        // applying a post-hoc filter. Do not follow junctions out of the selected
        // inventory or read linked source as ordinary repository evidence.
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            MatchType = MatchType.Simple,
            MatchCasing = MatchCasing.PlatformDefault
        };
        var results = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out string? directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!HasOrdinaryDirectoryChain(directory)) continue;
                foreach (string sub in Directory.EnumerateDirectories(directory, "*", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!NoiseDirectories.Contains(Path.GetFileName(sub))) pending.Push(sub);
                }

                foreach (string file in Directory.EnumerateFiles(directory, "*.cs", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    results.Add(file);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        cancellationToken.ThrowIfCancellationRequested();
        results.Sort(StringComparer.OrdinalIgnoreCase);
        cancellationToken.ThrowIfCancellationRequested();
        return results;
    }

    private static bool HasOrdinaryFilePath(string file)
    {
        var attributes = File.GetAttributes(file);
        return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0
            && HasOrdinaryDirectoryChain(Path.GetDirectoryName(file)!);
    }

    private static bool HasOrdinaryDirectoryChain(string directory)
    {
        try
        {
            for (DirectoryInfo? current = new(directory); current != null; current = current.Parent)
            {
                var attributes = current.Attributes;
                if (attributes == (FileAttributes)(-1)
                    || (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    return false;
            }
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static CSharpCodeIntelligenceGraph AnalyzeSources(
        IReadOnlyList<(string RelativePath, string Text)> sources) =>
        AnalyzeSources(sources, CancellationToken.None);

    public static CSharpCodeIntelligenceGraph AnalyzeSources(
        IReadOnlyList<(string RelativePath, string Text)> sources, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var graph = new CSharpCodeIntelligenceGraph();
        if (sources.Count == 0) return graph;

        List<SyntaxTree> trees = sources.Select(source =>
            CSharpSyntaxTree.ParseText(
                source.Text,
                new CSharpParseOptions(LanguageVersion.Latest),
                path: source.RelativePath, cancellationToken: cancellationToken)).ToList<SyntaxTree>();
        CSharpCompilation compilation = CSharpCompilation.Create(
            "PaRuX.CodeIntelligence.Index",
            trees,
            TrustedPlatformReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var bySymbol = new Dictionary<string, CodeIntelligenceNode>(StringComparer.Ordinal);
        var fileNodes = new Dictionary<string, CodeIntelligenceNode>(StringComparer.OrdinalIgnoreCase);

        foreach (SyntaxTree tree in trees)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = tree.FilePath.Replace('\\', '/');
            CodeIntelligenceNode fileNode = Node(
                "file:" + path,
                CodeIntelligenceNodeKind.File,
                Path.GetFileName(path),
                path,
                path,
                1,
                Math.Max(1, tree.GetText(cancellationToken).Lines.Count));
            graph.Nodes.Add(fileNode);
            fileNodes[path] = fileNode;

            SemanticModel model = compilation.GetSemanticModel(tree, ignoreAccessibility: true);
            SyntaxNode root = tree.GetRoot(cancellationToken);
            foreach (MemberDeclarationSyntax declaration in root.DescendantNodes().OfType<MemberDeclarationSyntax>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                ISymbol? symbol = declaration switch
                {
                    BaseNamespaceDeclarationSyntax ns => model.GetDeclaredSymbol(ns, cancellationToken),
                    BaseTypeDeclarationSyntax type => model.GetDeclaredSymbol(type, cancellationToken),
                    DelegateDeclarationSyntax del => model.GetDeclaredSymbol(del, cancellationToken),
                    MethodDeclarationSyntax method => model.GetDeclaredSymbol(method, cancellationToken),
                    ConstructorDeclarationSyntax ctor => model.GetDeclaredSymbol(ctor, cancellationToken),
                    PropertyDeclarationSyntax property => model.GetDeclaredSymbol(property, cancellationToken),
                    FieldDeclarationSyntax field => field.Declaration.Variables.Count == 1
                        ? model.GetDeclaredSymbol(field.Declaration.Variables[0], cancellationToken) : null,
                    _ => null
                };
                if (symbol == null || !IsSourceSymbol(symbol)) continue;
                CodeIntelligenceNodeKind? kind = KindOf(symbol);
                if (!kind.HasValue) continue;
                CodeIntelligenceNode node = FromSymbol(symbol, kind.Value, path);
                string key = SymbolKey(symbol);
                if (!bySymbol.TryAdd(key, node)) continue;
                graph.Nodes.Add(node);
                graph.Edges.Add(new CodeIntelligenceEdge(fileNode.Id, node.Id, CodeIntelligenceEdgeKind.Contains));
            }
        }

        var useKeys = new HashSet<(string Path, int Start, string Target)>();
        foreach (SyntaxTree tree in trees)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = tree.FilePath.Replace('\\', '/');
            SemanticModel model = compilation.GetSemanticModel(tree, ignoreAccessibility: true);
            SyntaxNode root = tree.GetRoot(cancellationToken);

            foreach (UsingDirectiveSyntax usingDirective in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (usingDirective.Name is not { IsMissing: false } name) continue;
                ISymbol? imported = model.GetSymbolInfo(name, cancellationToken).Symbol;
                if (imported != null && bySymbol.TryGetValue(SymbolKey(imported), out CodeIntelligenceNode? target))
                    graph.Edges.Add(new CodeIntelligenceEdge(fileNodes[path].Id, target.Id, CodeIntelligenceEdgeKind.Imports));
            }

            foreach (InvocationExpressionSyntax invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                IMethodSymbol? targetSymbol = model.GetSymbolInfo(invocation, cancellationToken).Symbol as IMethodSymbol;
                ISymbol? sourceSymbol = model.GetEnclosingSymbol(invocation.SpanStart, cancellationToken);
                CodeIntelligenceNode? source = FindContainingNode(sourceSymbol, bySymbol);
                CodeIntelligenceNode? target = FindNode(targetSymbol, bySymbol);
                if (source != null && target != null && source.Id != target.Id)
                {
                    graph.Edges.Add(new CodeIntelligenceEdge(source.Id, target.Id, CodeIntelligenceEdgeKind.Calls));
                    SyntaxToken name = invocation.Expression switch
                    {
                        SimpleNameSyntax simple => simple.Identifier,
                        MemberAccessExpressionSyntax access => access.Name.Identifier,
                        MemberBindingExpressionSyntax binding => binding.Name.Identifier,
                        _ => default
                    };
                    if (targetSymbol is not null && IsSourceSymbol(targetSymbol))
                        AddUse(tree, path, source, target, name, CodeIntelligenceEdgeKind.Calls);
                }
            }

            foreach (IdentifierNameSyntax identifier in root.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                ISymbol? targetSymbol = model.GetSymbolInfo(identifier, cancellationToken).Symbol;
                ISymbol? sourceSymbol = model.GetEnclosingSymbol(identifier.SpanStart, cancellationToken);
                CodeIntelligenceNode? source = FindContainingNode(sourceSymbol, bySymbol);
                CodeIntelligenceNode? target = FindNode(targetSymbol, bySymbol);
                if (source != null && target != null && source.Id != target.Id)
                {
                    graph.Edges.Add(new CodeIntelligenceEdge(source.Id, target.Id, CodeIntelligenceEdgeKind.References));
                    if (targetSymbol is not null && IsSourceSymbol(targetSymbol))
                        AddUse(tree, path, source, target, identifier.Identifier, CodeIntelligenceEdgeKind.References);
                }
            }
        }

        AddTestRelations(graph, cancellationToken);
        var seenEdges = new HashSet<CodeIntelligenceEdge>();
        var edges = new List<CodeIntelligenceEdge>(graph.Edges.Count);
        foreach (CodeIntelligenceEdge edge in graph.Edges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (seenEdges.Add(edge)) edges.Add(edge);
        }
        graph.Edges = edges;
        foreach (Diagnostic diagnostic in compilation.GetDiagnostics(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (diagnostic.Severity == DiagnosticSeverity.Error) graph.ErrorDiagnosticCount++;
            else if (diagnostic.Severity == DiagnosticSeverity.Warning) graph.WarningDiagnosticCount++;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return graph;

        void AddUse(SyntaxTree tree, string path, CodeIntelligenceNode source, CodeIntelligenceNode target,
            SyntaxToken token, CodeIntelligenceEdgeKind kind)
        {
            if (token.RawKind == 0 || token.IsMissing) return;
            var key = (path, token.SpanStart, target.Id);
            // Calls are observed first so an identifier at the same token is not
            // reported again as an independent reference.
            if (useKeys.Contains(key)) return;
            if (graph.UseSites.Count >= MaximumUseSites)
            {
                graph.UseSitesTruncated = true;
                return;
            }
            useKeys.Add(key);
            var position = tree.GetLineSpan(token.Span, cancellationToken).StartLinePosition;
            graph.UseSites.Add(new(source.Id, target.Id, kind, path, position.Line + 1, position.Character + 1));
        }
    }

    private static IEnumerable<MetadataReference> TrustedPlatformReferences()
    {
        string? value = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (string.IsNullOrWhiteSpace(value))
            return new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) };
        return value.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => MetadataReference.CreateFromFile(path));
    }

    private static CodeIntelligenceNode FromSymbol(ISymbol symbol, CodeIntelligenceNodeKind kind, string path)
    {
        FileLinePositionSpan span = symbol.Locations.First(location => location.IsInSource).GetLineSpan();
        // FullyQualifiedFormat's member options default to omitting the containing type, so a
        // method/property/field symbol displays as its bare name (e.g. "Run") rather than
        // "Caller.Run()" - identical to CodeIntelligenceNode.Name and useless for anything that
        // needs to recognize a "Type.Member" reference. CSharpErrorMessageFormat always qualifies
        // a member with its containing type (matching what SymbolKey already falls back to below).
        string full = symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        return Node(
            "symbol:" + Stable(full + "|" + path + "|" + span.StartLinePosition.Line),
            kind,
            symbol.Name,
            full,
            path,
            span.StartLinePosition.Line + 1,
            span.EndLinePosition.Line + 1);
    }

    private static CodeIntelligenceNode Node(
        string id, CodeIntelligenceNodeKind kind, string name, string full,
        string path, int start, int end) => new(id, kind, name, full, path, start, end);

    private static CodeIntelligenceNode? FindNode(ISymbol? symbol, IReadOnlyDictionary<string, CodeIntelligenceNode> nodes)
    {
        if (symbol == null) return null;
        if (nodes.TryGetValue(SymbolKey(symbol), out CodeIntelligenceNode? exact)) return exact;
        if (symbol.OriginalDefinition != null
            && nodes.TryGetValue(SymbolKey(symbol.OriginalDefinition), out CodeIntelligenceNode? original)) return original;
        return null;
    }

    private static CodeIntelligenceNode? FindContainingNode(
        ISymbol? symbol,
        IReadOnlyDictionary<string, CodeIntelligenceNode> nodes)
    {
        while (symbol != null)
        {
            CodeIntelligenceNode? node = FindNode(symbol, nodes);
            if (node != null) return node;
            symbol = symbol.ContainingSymbol;
        }
        return null;
    }

    private static CodeIntelligenceNodeKind? KindOf(ISymbol symbol) => symbol switch
    {
        INamespaceSymbol => CodeIntelligenceNodeKind.Namespace,
        INamedTypeSymbol => CodeIntelligenceNodeKind.Type,
        IMethodSymbol => CodeIntelligenceNodeKind.Method,
        IPropertySymbol => CodeIntelligenceNodeKind.Property,
        IFieldSymbol => CodeIntelligenceNodeKind.Field,
        _ => null
    };

    private static bool IsSourceSymbol(ISymbol symbol) => symbol.Locations.Any(location => location.IsInSource);

    private static string SymbolKey(ISymbol symbol)
    {
        // FullyQualifiedFormat does not include enough member qualification to distinguish every
        // method. In particular, System.Console.WriteLine and a source type's WriteLine can
        // collapse to the same display key and fabricate an internal call edge. Roslyn's
        // documentation id includes the containing namespace/type and the complete signature.
        return symbol.GetDocumentationCommentId()
            ?? symbol.ContainingAssembly?.Identity + "|"
                + symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
    }

    private static string Stable(string value)
    {
        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash.AsSpan(0, 12)).ToLowerInvariant();
    }

    private static void AddTestRelations(CSharpCodeIntelligenceGraph graph, CancellationToken cancellationToken)
    {
        var firstTypeByName = new Dictionary<string, CodeIntelligenceNode>(StringComparer.OrdinalIgnoreCase);
        var tests = new List<CodeIntelligenceNode>();
        foreach (CodeIntelligenceNode type in graph.Nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (type.Kind != CodeIntelligenceNodeKind.Type) continue;
            firstTypeByName.TryAdd(type.Name, type);
            if (type.Name.EndsWith("Tests", StringComparison.OrdinalIgnoreCase)
                || type.Name.EndsWith("Test", StringComparison.OrdinalIgnoreCase))
                tests.Add(type);
        }
        foreach (CodeIntelligenceNode test in tests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string baseName = test.Name.EndsWith("Tests", StringComparison.OrdinalIgnoreCase)
                ? test.Name[..^5]
                : test.Name[..^4];
            if (firstTypeByName.TryGetValue(baseName, out CodeIntelligenceNode? production))
                graph.Edges.Add(new CodeIntelligenceEdge(test.Id, production.Id, CodeIntelligenceEdgeKind.Tests, .85));
        }
    }
}
