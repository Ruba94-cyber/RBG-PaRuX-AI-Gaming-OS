using Acornima;
using Acornima.Ast;
using PaRuX.Contracts;

namespace PaRuX.Server.ContextGraph;

/// <summary>Syntax-only ECMAScript declarations; never loads imports or runs project code.</summary>
internal static class JavaScriptDeclarationIndex
{
    internal static bool SupportsExtension(string extension) => extension is ".js" or ".mjs" or ".cjs";

    private const int MaxCharacters = 256 * 1024;
    private const int MaxTokens = 24 * 1024;
    private const int MaxDeclarations = 1024;
    private const int MaxNameCharacters = 240;
    internal const string NavigationBindingKind = "javascript binding";

    /// <summary>One synchronous projection's exact source only; never shared across files or witnesses.</summary>
    internal sealed class FileSyntax(string extension, string[] lines, CancellationToken cancellationToken,
        Action? onParseAttempt = null)
    {
        private bool _attempted;
        private Acornima.Ast.Program? _syntax;

        internal bool IsFor(string requestedExtension, string[] requestedLines, CancellationToken requestedToken) =>
            extension == requestedExtension && ReferenceEquals(lines, requestedLines) && cancellationToken == requestedToken;

        internal Acornima.Ast.Program? GetOrParse()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_attempted)
            {
                onParseAttempt?.Invoke();
                _syntax = Parse(extension, lines, cancellationToken);
                _attempted = true; // a bounded refusal has also consumed this source's one parse
            }
            return _syntax;
        }
    }

    private static Acornima.Ast.Program? SyntaxFor(string extension, string[] lines, CancellationToken ct,
        FileSyntax? fileSyntax) =>
        fileSyntax?.IsFor(extension, lines, ct) == true
            ? fileSyntax.GetOrParse() : Parse(extension, lines, ct);

    internal static List<(string Name, string Signature, int LineNumber)>? TryRead(
        string extension, string[] lines, CancellationToken cancellationToken, FileSyntax? fileSyntax = null,
        int navigationBindingBudget = 0)
    {
        var syntax = SyntaxFor(extension, lines, cancellationToken, fileSyntax);
        if (syntax == null) return null;

        var rows = new List<(string Name, string Signature, int LineNumber)>();
        var seen = new HashSet<(string Name, string Signature, int LineNumber)>();
        var callableFields = new List<Identifier>();
        List<(Identifier Binding, ClassExpression Type)>? classBindings = null;
        List<(string Name, string Kind, int Line)>? literalMembers = null;
        List<(Identifier Binding, ObjectExpression Value)>? objectBindings = null;
        List<(Identifier Binding, ClassBody Body, bool Eligible)>? staticClassOwners = null;
        bool staticClassOwnersOverflow = false;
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
                    if (type.Id is { } className)
                    {
                        Add(className, "class");
                        RememberStaticClassOwner(className, type.Body, eligible: true);
                    }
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
                        else RememberLiteral(member);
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
                        {
                            (classBindings ??= []).Add((localClass, classExpression));
                            RememberStaticClassOwner(localClass, classExpression.Body, variables.Kind == VariableDeclarationKind.Const);
                        }
                        else if (variables.Kind == VariableDeclarationKind.Const
                            && (objectBindings?.Count ?? 0) < MaxDeclarations
                            && variable is { Id: Identifier localObject, Init: ObjectExpression objectExpression }
                            && localObject.Name.Length <= MaxNameCharacters)
                            (objectBindings ??= []).Add((localObject, objectExpression));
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
                    else RememberLiteral(member);
                    if (rows.Count == MaxDeclarations) break;
                }
            }
        // Append exact literal keys after every declaration from the previous
        // epoch. Their extra navigation rows must not displace earlier symbols.
        if (literalMembers is not null)
            foreach (var (name, kind, line) in literalMembers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rows.Count == MaxDeclarations) break;
                AddAt(name, kind, line);
            }
        // A direct const object's concise methods are saved source locations,
        // not call targets or proof of the object's eventual runtime shape.
        if (objectBindings is not null)
            foreach (var (binding, value) in objectBindings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rows.Count == MaxDeclarations) break;
                AppendObjectMethods(binding, value);
            }
        // Preserve the full older declaration budget, including object aliases.
        // Names here describe source declarations, not runtime dispatch.
        Dictionary<string, int>? classOwnerCounts = null;
        if (staticClassOwners is not null && !staticClassOwnersOverflow && rows.Count < MaxDeclarations)
        {
            var ownerCounts = classOwnerCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (binding, _, _) in staticClassOwners)
                ownerCounts[binding.Name] = ownerCounts.GetValueOrDefault(binding.Name) + 1;
            if (objectBindings is not null)
                foreach (var (binding, _) in objectBindings)
                    ownerCounts[binding.Name] = ownerCounts.GetValueOrDefault(binding.Name) + 1;

            foreach (var (binding, body, eligible) in staticClassOwners)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rows.Count == MaxDeclarations) break;
                if (eligible && ownerCounts[binding.Name] == 1) AppendClassMembers(binding, body, isStatic: true);
            }
            // Append instance declarations only after all older static aliases.
            foreach (var (binding, body, eligible) in staticClassOwners)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rows.Count == MaxDeclarations) break;
                if (eligible && ownerCounts[binding.Name] == 1) AppendClassMembers(binding, body, isStatic: false);
            }
        }
        // A callable assigned to a static key is also a source declaration.
        // Keep all older rows ahead of this additional, syntax-only projection.
        if (objectBindings is { Count: < MaxDeclarations } && !staticClassOwnersOverflow && rows.Count < MaxDeclarations)
        {
            var ownerCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (binding, _) in objectBindings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ownerCounts[binding.Name] = ownerCounts.GetValueOrDefault(binding.Name) + 1;
            }
            if (staticClassOwners is not null)
                foreach (var (binding, _, _) in staticClassOwners)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ownerCounts[binding.Name] = ownerCounts.GetValueOrDefault(binding.Name) + 1;
                }
            foreach (var (binding, value) in objectBindings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rows.Count == MaxDeclarations) break;
                if (ownerCounts[binding.Name] == 1) AppendObjectMethods(binding, value, callableProperties: true);
            }
        }
        // Append after the complete earlier projection. Instance field values
        // are own properties, not prototype methods; do not alias them here.
        if (staticClassOwners is not null && classOwnerCounts is not null)
            foreach (var (binding, body, eligible) in staticClassOwners)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rows.Count == MaxDeclarations) break;
                if (eligible && classOwnerCounts[binding.Name] == 1)
                    AppendClassMembers(binding, body, isStatic: true, callableFields: true);
            }
        if (rows.Count < Math.Min(navigationBindingBudget, MaxDeclarations))
            AppendNavigationBindings();
        cancellationToken.ThrowIfCancellationRequested();
        return rows;

        void AppendNavigationBindings()
        {
            // Keep the entire earlier projection's order and budget. Count
            // declaration names before appending, so an overflow or duplicate
            // cannot make another declaration look like its unique binding.
            var bindings = new List<Identifier>();
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int inspectedNodes = 0;
            foreach (Statement topLevel in syntax.Body)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Node? node = topLevel is ExportNamedDeclaration named ? named.Declaration : topLevel;
                if (node is not VariableDeclaration { Kind: VariableDeclarationKind.Const or
                    VariableDeclarationKind.Let or VariableDeclarationKind.Var } variables) continue;
                foreach (VariableDeclarator declaration in variables.Declarations)
                    if (!ReadBinding(declaration.Id, declaration.Init is not
                        (ArrowFunctionExpression or FunctionExpression or ClassExpression), depth: 0))
                        return;
            }

            var existing = rows.Select(row => row.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (Identifier binding in bindings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rows.Count >= Math.Min(navigationBindingBudget, MaxDeclarations)) break;
                if (counts[binding.Name] == 1 && !existing.Contains(binding.Name)
                    && binding.End - binding.Start == binding.Name.Length
                    && SavedRepoSymbolSearchPolicy.IsSafeName(binding.Name))
                    Add(binding, NavigationBindingKind);
            }

            bool ReadBinding(Node? binding, bool offer, int depth)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (binding is null) return true; // array elision is not a declaration
                if (depth > 16 || ++inspectedNodes > MaxTokens) return false;
                switch (binding)
                {
                    case Identifier name:
                        counts[name.Name] = counts.GetValueOrDefault(name.Name) + 1;
                        if (offer)
                        {
                            if (bindings.Count == MaxDeclarations) return false;
                            bindings.Add(name);
                        }
                        return true;
                    case AssignmentPattern assignment:
                        return ReadBinding(assignment.Left, offer, depth + 1);
                    case RestElement rest:
                        return ReadBinding(rest.Argument, offer, depth + 1);
                    case ObjectPattern obj:
                        foreach (Node property in obj.Properties)
                        {
                            if (property is AssignmentProperty item)
                            {
                                if (!ReadBinding(item.Value, offer, depth + 1)) return false;
                            }
                            else if (property is not RestElement || !ReadBinding(property, offer, depth + 1)) return false;
                        }
                        return true;
                    case ArrayPattern array:
                        foreach (Node? element in array.Elements)
                            if (!ReadBinding(element, offer, depth + 1)) return false;
                        return true;
                    default:
                        return false;
                }
            }
        }

        void RememberStaticClassOwner(Identifier binding, ClassBody body, bool eligible)
        {
            if ((staticClassOwners?.Count ?? 0) >= MaxDeclarations)
            {
                staticClassOwnersOverflow = true;
                return;
            }
            (staticClassOwners ??= []).Add((binding, body, eligible));
        }

        void AppendClassMembers(Identifier binding, ClassBody body, bool isStatic, bool callableFields = false)
        {
            // Another public declaration on the same side can shadow this key. An
            // unknown computed key or static block prevents precise guidance
            // for this class, but cannot suppress another exact class.
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var duplicates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Node member in body.Body)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (member is StaticBlock) return;
                (Expression? key, bool computed) = member switch
                {
                    MethodDefinition method when method.Static == isStatic => (method.Key, method.Computed),
                    PropertyDefinition field when field.Static == isStatic => (field.Key, field.Computed),
                    _ => (null, false)
                };
                if (key is null or PrivateIdentifier) continue;
                if (ReadStaticClassKey(key, computed) is not { } name) return;
                if (!names.Add(name)) duplicates.Add(name);
            }

            foreach (Node member in body.Body)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rows.Count == MaxDeclarations) return;
                (Expression? token, bool computed) = member switch
                {
                    PropertyDefinition { Value: ArrowFunctionExpression or FunctionExpression } field
                        when callableFields && field.Static == isStatic => (field.Key, field.Computed),
                    MethodDefinition { Kind: PropertyKind.Method } method
                        when !callableFields && method.Static == isStatic => (method.Key, method.Computed),
                    _ => (null, false)
                };
                if (token is null || ReadStaticClassKey(token, computed) is not { } key || duplicates.Contains(key)
                    || key is "constructor" or "__proto__" || key.Contains('.') || key != key.Trim()) continue;
                string qualified = binding.Name + (isStatic ? "." : ".prototype.") + key;
                if (SavedRepoSymbolSearchPolicy.IsSafeName(key) && SavedRepoSymbolSearchPolicy.IsSafeName(qualified))
                    AddAt(qualified, callableFields ? "static callable field" : isStatic ? "static method" : "instance method",
                        token.Location.Start.Line);
            }
        }

        static string? ReadStaticClassKey(Expression key, bool computed) => key switch
        {
            Identifier id when !computed => id.Name,
            StringLiteral { Value: string name } => name,
            _ => null
        };

        void AppendObjectMethods(Identifier binding, ObjectExpression value, bool callableProperties = false)
        {
            // Unknown spread/computed names can shadow any key. Suppress this
            // object only; known duplicate keys suppress their own location.
            // Saved navigation matches names case-insensitively. A new
            // callable alias must also be exact under that lookup policy.
            StringComparer comparer = callableProperties ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var names = new HashSet<string>(comparer);
            var duplicates = new HashSet<string>(comparer);
            foreach (Node member in value.Properties)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (member is not ObjectProperty property || ReadStaticObjectKey(property) is not { } key) return;
                if (!names.Add(key)) duplicates.Add(key);
            }

            foreach (Node member in value.Properties)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rows.Count == MaxDeclarations) return;
                if (member is not ObjectProperty property
                    || ReadStaticObjectKey(property) is not { } key || duplicates.Contains(key)
                    || key == "__proto__" || key.Contains('.') || key != key.Trim()) continue;
                bool eligible = callableProperties
                    ? property is { Method: false, Kind: PropertyKind.Init,
                        Value: ArrowFunctionExpression or FunctionExpression }
                    : property is { Method: true, Kind: PropertyKind.Init or PropertyKind.Method,
                        Value: FunctionExpression };
                if (!eligible) continue;

                string qualified = binding.Name + "." + key;
                if (SavedRepoSymbolSearchPolicy.IsSafeName(key) && SavedRepoSymbolSearchPolicy.IsSafeName(qualified))
                    AddAt(qualified, callableProperties ? "object callable property" : "object method",
                        property.Key.Location.Start.Line);
            }
        }

        static string? ReadStaticObjectKey(ObjectProperty property) => property.Key switch
        {
            Identifier id when !property.Computed => id.Name,
            StringLiteral { Value: string name } => name,
            _ => null
        };

        void RememberLiteral(Node member)
        {
            if ((literalMembers?.Count ?? 0) >= MaxDeclarations) return;
            // Do not evaluate even apparently constant computations; only a
            // direct string literal proves the property name and source token.
            (StringLiteral? key, string kind) = member switch
            {
                MethodDefinition { Key: StringLiteral method } => (method, "method"),
                PropertyDefinition { Key: StringLiteral field,
                    Value: ArrowFunctionExpression or FunctionExpression } => (field, "callable field"),
                _ => (null, "")
            };
            if (key is { Value: { Length: <= MaxNameCharacters } name } && name != "constructor"
                && SavedRepoSymbolSearchPolicy.IsSafeName(name))
                (literalMembers ??= []).Add((name, kind, key.Location.Start.Line));
        }

        bool Add(Identifier name, string kind) => AddAt(name.Name, kind, name.Location.Start.Line);

        bool AddAt(string name, string kind, int line)
        {
            if (rows.Count >= MaxDeclarations || name.Length > MaxNameCharacters) return false;
            var declaration = (name, kind + " " + name, line);
            if (!seen.Add(declaration)) return false;
            rows.Add(declaration);
            return true;
        }
    }

    // Explicit file modes do not need a best-effort interpretation of text
    // that the real JavaScript parser did not confirm as a source dependency.
    internal static bool RequiresOwnedModuleSyntax(string extension) => extension is ".mjs" or ".cjs";

    internal static bool SupportsStaticRelativeImports(string extension) => SupportsExtension(extension);

    internal static IEnumerable<string> ReadStaticRelativeImports(string extension, string[] lines, CancellationToken ct,
        FileSyntax? fileSyntax = null)
    {
        if (!SupportsStaticRelativeImports(extension)) yield break;
        bool commonJs = extension == ".cjs";
        bool mightHaveModuleDeclaration = false;
        foreach (string line in lines)
        {
            ct.ThrowIfCancellationRequested();
            bool mightMatch = commonJs ? line.Contains("require", StringComparison.Ordinal)
                : line.Contains("import", StringComparison.Ordinal) || line.Contains("export", StringComparison.Ordinal);
            if (mightMatch) { mightHaveModuleDeclaration = true; break; }
        }
        if (!mightHaveModuleDeclaration || SyntaxFor(extension, lines, ct, fileSyntax) is not { } syntax) yield break;
        if (commonJs)
        {
            foreach (string spec in ReadCommonJsLiteralImports(syntax, ct)) yield return spec;
            yield break;
        }
        foreach (Statement statement in syntax.Body)
        {
            ct.ThrowIfCancellationRequested();
            if (statement is not ImportDeclaration { Specifiers.Count: 0 } bare) continue;
            if (RequiresOwnedModuleSyntax(extension))
            {
                if (TryReadSimpleRelativeModule(bare.Source, out string exact)) yield return exact;
            }
            else if (bare.Source.Value is string spec
                && (spec.StartsWith("./", StringComparison.Ordinal) || spec.StartsWith("../", StringComparison.Ordinal))
                && spec.Length <= 1024 && !spec.Any(char.IsControl))
                yield return spec;
        }

        // Append after the complete older bare-import projection. Do not replace
        // its priority under a caller's bounded import-spec budget.
        foreach (Statement statement in syntax.Body)
        {
            ct.ThrowIfCancellationRequested();
            StringLiteral? literal = statement switch
            {
                ImportDeclaration import when HasNamedBindings(import, ct) => import.Source,
                ExportNamedDeclaration named => named.Source,
                ExportAllDeclaration star => star.Source,
                _ => null
            };
            if (literal is not null && TryReadSimpleRelativeModule(literal, out string spec))
                yield return spec;
        }

        // Default and namespace bindings are a lower-priority addition. The
        // earlier heuristic, bare, named and re-export lanes retain their budget.
        foreach (Statement statement in syntax.Body)
        {
            ct.ThrowIfCancellationRequested();
            if (statement is ImportDeclaration import && HasOnlyDefaultOrNamespaceBindings(import, ct)
                && TryReadSimpleRelativeModule(import.Source, out string spec))
                yield return spec;
        }

        if (syntax.SourceType != SourceType.Module) yield break;

        // The target can be known syntactically even though import() is a
        // runtime operation. Append only direct module-body awaits of one
        // exact local literal; this is a dependency hint, not execution proof.
        foreach (Statement statement in syntax.Body)
        {
            ct.ThrowIfCancellationRequested();
            if (statement is ExpressionStatement { Expression: AwaitExpression awaitCall })
            {
                if (ReadAwaitedLiteralImport(awaitCall) is { } expressionSpec) yield return expressionSpec;
            }
            else if ((statement is ExportNamedDeclaration named ? named.Declaration : statement) is VariableDeclaration variables)
                foreach (VariableDeclarator variable in variables.Declarations)
                {
                    ct.ThrowIfCancellationRequested();
                    if (variable is { Id: Identifier, Init: AwaitExpression initializer }
                        && ReadAwaitedLiteralImport(initializer) is { } boundSpec)
                        yield return boundSpec;
                }
        }
    }

    private static string? ReadAwaitedLiteralImport(AwaitExpression awaited) =>
        awaited.Argument is ImportExpression { Source: StringLiteral literal, Options: null, Phase: ImportPhase.None }
            && TryReadSimpleRelativeModule(literal, out string spec) ? spec : null;

    private static IReadOnlyList<string> ReadCommonJsLiteralImports(Acornima.Ast.Program syntax, CancellationToken ct)
    {
        var specs = new List<string>();
        var destructuredSpecs = new List<string>();
        var recognizedCallees = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        foreach (Statement statement in syntax.Body)
        {
            ct.ThrowIfCancellationRequested();
            if (statement is ExpressionStatement { Expression: CallExpression call }) Add(call, specs);
            else if (statement is VariableDeclaration variables)
                foreach (VariableDeclarator variable in variables.Declarations)
                {
                    ct.ThrowIfCancellationRequested();
                    if (variable is { Id: Identifier, Init: CallExpression init }) Add(init, specs);
                    else if (variables.Kind == VariableDeclarationKind.Const
                        && variable is { Id: ObjectPattern pattern, Init: CallExpression destructured }
                        && IsSimpleObjectBinding(pattern, ct))
                        Add(destructured, destructuredSpecs, requireExactLiteral: true);
                }
        }
        if (specs.Count == 0 && destructuredSpecs.Count == 0) return specs;

        // This is a conservative static hint, not a CommonJS loader simulation.
        // Any other visible use could shadow, rebind or make the loader ambiguous.
        var pending = new Stack<Node>();
        pending.Push(syntax);
        while (pending.TryPop(out Node? node))
        {
            ct.ThrowIfCancellationRequested();
            if (node is WithStatement or Identifier { Name: "eval" }
                || (node is Identifier { Name: "require" } && !recognizedCallees.Contains(node)))
                return Array.Empty<string>();
            foreach (Node child in node.ChildNodes)
                pending.Push(child);
        }
        // Preserve older exact hints and their priority under the caller's budget.
        specs.AddRange(destructuredSpecs);
        return specs;

        void Add(CallExpression call, List<string> destination, bool requireExactLiteral = false)
        {
            if (call.Optional || call.Callee is not Identifier { Name: "require" } callee
                || callee.End - callee.Start != "require".Length) return; // no escaped callee aliases
            if (call.Arguments.Count == 1 && call.Arguments[0] is StringLiteral literal
                && TryReadSimpleRelativeModule(literal, out string spec))
            {
                recognizedCallees.Add(callee);
                destination.Add(spec);
            }
            else if (!requireExactLiteral) recognizedCallees.Add(callee);
        }

        static bool IsSimpleObjectBinding(ObjectPattern pattern, CancellationToken ct)
        {
            if (pattern.Properties.Count == 0) return false;
            foreach (Node property in pattern.Properties)
            {
                ct.ThrowIfCancellationRequested();
                // This is only evidence of the exact module path, never that
                // any named export or destructured binding exists at runtime.
                if (property is not AssignmentProperty
                    { Computed: false, Key: Identifier or StringLiteral, Value: Identifier }) return false;
            }
            return true;
        }
    }

    private static bool HasOnlyDefaultOrNamespaceBindings(ImportDeclaration import, CancellationToken ct)
    {
        if (import.Specifiers.Count == 0) return false;
        foreach (var specifier in import.Specifiers)
        {
            ct.ThrowIfCancellationRequested();
            if (specifier is not (ImportDefaultSpecifier or ImportNamespaceSpecifier)) return false;
        }
        return true;
    }

    private static bool HasNamedBindings(ImportDeclaration import, CancellationToken ct)
    {
        foreach (var specifier in import.Specifiers)
        {
            ct.ThrowIfCancellationRequested();
            if (specifier is ImportSpecifier) return true;
        }
        return false;
    }

    private static bool TryReadSimpleRelativeModule(StringLiteral literal, out string spec)
    {
        spec = literal.Value;
        if (spec.Length is < 4 or > 1024
            || !(spec.StartsWith("./", StringComparison.Ordinal) || spec.StartsWith("../", StringComparison.Ordinal))
            || !SupportsExtension(Path.GetExtension(spec).ToLowerInvariant()))
            return false;
        string raw = literal.Raw;
        if (raw.Length != spec.Length + 2 || raw[0] is not ('\'' or '"')
            || raw[^1] != raw[0] || !raw.AsSpan(1, spec.Length).SequenceEqual(spec.AsSpan()))
            return false; // no decoding/escape aliases
        foreach (char c in spec)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '/')) return false;
        // Refuse redundant separators and trailing-dot alias segments instead
        // of guessing at URL normalization or Windows alias spelling.
        if (spec.Contains("//", StringComparison.Ordinal)) return false;
        foreach (string segment in spec.Split('/'))
            if (segment is not ("." or "..") && segment.EndsWith('.')) return false;
        return true;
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
