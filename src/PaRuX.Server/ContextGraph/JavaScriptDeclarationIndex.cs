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

        var rows = new List<(string Name, string Signature, int LineNumber)>();
        var seen = new HashSet<(string Name, string Signature, int LineNumber)>();
        var callableFields = new List<Identifier>();
        List<Identifier>? classBindings = null;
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
                            && variable is { Id: Identifier localClass, Init: ClassExpression }
                            && localClass.Name.Length <= MaxNameCharacters)
                            (classBindings ??= []).Add(localClass);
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
        if (classBindings is not null)
            foreach (Identifier binding in classBindings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rows.Count == MaxDeclarations) break;
                Add(binding, "class");
            }
        cancellationToken.ThrowIfCancellationRequested();
        return rows;

        void Add(Identifier name, string kind)
        {
            if (rows.Count >= MaxDeclarations || name.Name.Length > MaxNameCharacters) return;
            var declaration = (name.Name, kind + " " + name.Name, name.Location.Start.Line);
            if (seen.Add(declaration)) rows.Add(declaration);
        }
    }

    private sealed class TokenBudgetExceededException : Exception;
}
