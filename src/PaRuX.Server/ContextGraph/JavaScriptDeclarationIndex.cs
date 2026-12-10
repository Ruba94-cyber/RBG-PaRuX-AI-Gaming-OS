using Acornima;
using Acornima.Ast;

namespace PaRuX.Server.ContextGraph;

/// <summary>Syntax-only ECMAScript declarations; never loads imports or runs project code.</summary>
internal static class JavaScriptDeclarationIndex
{
    internal static bool SupportsExtension(string extension) => extension is ".js" or ".mjs" or ".cjs";

    private const int MaxCharacters = 256 * 1024;
    private const int MaxTokens = 24 * 1024;
    private const int MaxDeclarations = 1024;
    private const int MaxNameCharacters = 240;

    internal static List<(string Name, string Signature, int LineNumber)>? TryRead(
        string extension, string[] lines, CancellationToken cancellationToken)
    {
        var syntax = Parse(extension, lines, cancellationToken);
        if (syntax == null) return null;

        var rows = new List<(string Name, string Signature, int LineNumber)>();
        var seen = new HashSet<(string Name, string Signature, int LineNumber)>();
        var callableFields = new List<Identifier>();
        List<(Identifier Binding, ClassExpression Type)>? classBindings = null;
        foreach (Statement statement in syntax.Body)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Node? declaration = statement switch
            {
                ExportNamedDeclaration named => named.Declaration,
                ExportDefaultDeclaration defaulted => defaulted.Declaration,
                _ => statement
            };
            switch (declaration)
            {
                case FunctionDeclaration { Id: Identifier name }:
                    Add(name, "function");
                    break;
                case ClassDeclaration type:
                    if (type.Id is { } className) Add(className, "class");
                    foreach (var member in type.Body.Body)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (member is MethodDefinition { Computed: false, Key: Identifier method }
                            && method.Name != "constructor")
                            Add(method, "method");
                        else if (callableFields.Count < MaxDeclarations &&
                            member is PropertyDefinition { Computed: false, Key: Identifier field,
                                Value: ArrowFunctionExpression or FunctionExpression } &&
                            field.Name.Length <= MaxNameCharacters)
                            callableFields.Add(field);
                        if (rows.Count == MaxDeclarations) break;
                    }
                    break;
                case VariableDeclaration variables:
                    foreach (VariableDeclarator variable in variables.Declarations)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (variable is { Id: Identifier binding, Init: ArrowFunctionExpression or FunctionExpression })
                            Add(binding, "function");
                        else if ((classBindings?.Count ?? 0) < MaxDeclarations
                            && variable is { Id: Identifier localClass, Init: ClassExpression classExpression }
                            && localClass.Name.Length <= MaxNameCharacters)
                            (classBindings ??= []).Add((localClass, classExpression));
                        if (rows.Count == MaxDeclarations) break;
                    }
                    break;
            }
            if (rows.Count == MaxDeclarations) break;
        }
        // Preserve the previous declaration order and budget priority. An
        // unchanged-source refresh must not displace already indexed symbols.
        foreach (Identifier field in callableFields)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rows.Count == MaxDeclarations) break;
            Add(field, "callable field");
        }
        // A class expression's optional identifier is private to the class
        // body. Index the outer binding after all previous projections.
        List<ClassExpression>? indexedClassExpressions = null;
        if (classBindings is not null)
            foreach (var (binding, type) in classBindings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rows.Count == MaxDeclarations) break;
                if (Add(binding, "class"))
                    (indexedClassExpressions ??= []).Add(type);
            }
        // Public identifier methods of direct class bindings append after the
        // entire older projection, including the class bindings themselves.
        if (indexedClassExpressions is not null)
            foreach (ClassExpression type in indexedClassExpressions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rows.Count == MaxDeclarations) break;
                foreach (var member in type.Body.Body)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (member is MethodDefinition { Computed: false, Key: Identifier method }
                        && method.Name != "constructor")
                        Add(method, "method");
                    if (rows.Count == MaxDeclarations) break;
                }
            }
        // Append callable fields only after every previously projected method.
        // Refreshing unchanged source must not displace any existing declaration.
        if (indexedClassExpressions is not null)
            foreach (ClassExpression type in indexedClassExpressions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rows.Count == MaxDeclarations) break;
                foreach (var member in type.Body.Body)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (member is PropertyDefinition { Computed: false, Key: Identifier field,
                        Value: ArrowFunctionExpression or FunctionExpression })
                        Add(field, "callable field");
                    if (rows.Count == MaxDeclarations) break;
                }
            }
        cancellationToken.ThrowIfCancellationRequested();
        return rows;

        bool Add(Identifier name, string kind)
        {
            if (rows.Count >= MaxDeclarations || name.Name.Length > MaxNameCharacters) return false;
            var declaration = (name.Name, kind + " " + name.Name, name.Location.Start.Line);
            if (!seen.Add(declaration)) return false;
            rows.Add(declaration);
            return true;
        }
    }

    internal static bool SupportsBareRelativeImports(string extension) => extension is ".js" or ".mjs";

    internal static IEnumerable<string> ReadBareRelativeImports(string extension, string[] lines, CancellationToken ct)
    {
        if (!SupportsBareRelativeImports(extension)) yield break;
        bool mightImport = false;
        foreach (string line in lines)
        {
            ct.ThrowIfCancellationRequested();
            if (line.Contains("import", StringComparison.Ordinal)) { mightImport = true; break; }
        }
        if (!mightImport || Parse(extension, lines, ct) is not { } syntax) yield break;
        foreach (Statement statement in syntax.Body)
        {
            ct.ThrowIfCancellationRequested();
            if (statement is ImportDeclaration { Specifiers.Count: 0, Source.Value: string spec }
                && (spec.StartsWith("./", StringComparison.Ordinal) || spec.StartsWith("../", StringComparison.Ordinal))
                && spec.Length <= 1024 && !spec.Any(char.IsControl))
                yield return spec;
        }
    }

    private static Acornima.Ast.Program? Parse(string extension, string[] lines, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long length = 0;
        foreach (string line in lines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            length += line.Length + 1L;
            if (length > MaxCharacters) return null;
        }
        string source = string.Join('\n', lines);
        int tokens = 0;
        var parser = new Parser(new ParserOptions
        {
            Tolerant = false,
            OnToken = (in Token token) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++tokens > MaxTokens) throw new TokenBudgetExceededException();
            }
        });
        Acornima.Ast.Program syntax;
        try
        {
            if (extension == ".cjs") syntax = parser.ParseScript(source);
            else if (extension == ".mjs") syntax = parser.ParseModule(source);
            else
            {
                try { syntax = parser.ParseModule(source); }
                catch (SyntaxErrorException) { syntax = parser.ParseScript(source); }
            }
        }
        catch (Exception ex) when (ex is SyntaxErrorException or InsufficientExecutionStackException or TokenBudgetExceededException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }

        return syntax;
    }

    private sealed class TokenBudgetExceededException : Exception;
}
