using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace PaRuX.Intelligence;

/// <summary>Syntax-only declarations for bounded repository indexing; never builds or loads the project.</summary>
public static class CSharpDeclarationIndex
{
    private const int MaxCharacters = 256 * 1024;
    private const int MaxDeclarations = 1024;
    private const int MaxSignatureCharacters = 300;

    public static List<(string Name, string Signature, int LineNumber)>? TryRead(
        string[] lines, CancellationToken cancellationToken = default) =>
        TryReadCore(lines, SourceCodeKind.Regular, cancellationToken);

    /// <summary>Parse ordinary C# script declarations without binding or resolving script directives.</summary>
    public static List<(string Name, string Signature, int LineNumber)>? TryReadScript(
        string[] lines, CancellationToken cancellationToken = default) =>
        TryReadCore(lines, SourceCodeKind.Script, cancellationToken);

    private static List<(string Name, string Signature, int LineNumber)>? TryReadCore(
        string[] lines, SourceCodeKind kind, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long size = 0;
        foreach (string line in lines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            size += line.Length + 1L;
            if (size > MaxCharacters) return null;
        }
        var tree = CSharpSyntaxTree.ParseText(string.Join('\n', lines),
            new CSharpParseOptions(LanguageVersion.Latest, kind: kind), cancellationToken: cancellationToken);
        var root = tree.GetRoot(cancellationToken);
        if (root.ContainsDiagnostics
            && tree.GetDiagnostics(cancellationToken).Any(d => d.Severity == DiagnosticSeverity.Error))
            return null;

        var result = new List<(string, string, int)>();
        var operators = new List<OperatorDeclarationSyntax>();
        bool operatorsOverflow = false;
        List<EnumMemberDeclarationSyntax>? enumMembers = null;
        List<ConversionOperatorDeclarationSyntax>? conversions = null;
        bool conversionsOverflow = false;
        List<(SyntaxToken Record, SyntaxToken Parameter)>? recordParameters = null;
        List<MethodDeclarationSyntax>? localFunctionOwners = null;
        List<(MethodDeclarationSyntax Method, BlockSyntax Body, string Name, string Label)>? nestedLocalRoots = null;
        List<DestructorDeclarationSyntax>? finalizers = null;
        bool finalizersOverflow = false;
        List<BaseNamespaceDeclarationSyntax>? namespaces = null;
        List<UsingDirectiveSyntax>? usingAliases = null;
        List<ExternAliasDirectiveSyntax>? externAliases = null;
        bool externAliasesOverflow = false;
        List<(TypeDeclarationSyntax Owner, SyntaxToken Parameter)>? primaryParameters = null;
        bool primaryParametersOverflow = false;
        List<(TypeDeclarationSyntax Owner, SyntaxToken Parameter)>? typeParameters = null;
        bool typeParametersOverflow = false;
        List<MethodDeclarationSyntax>? genericMethods = null;
        List<(TypeDeclarationSyntax Owner, ExplicitInterfaceSpecifierSyntax Scope, SyntaxToken Member, bool Indexer)>? explicitMembers = null;
        List<(TypeDeclarationSyntax Owner, SyntaxToken Member)>? ordinaryMethods = null;
        List<(TypeDeclarationSyntax Owner, SyntaxToken Member)>? ordinaryProperties = null;
        List<(TypeDeclarationSyntax Owner, SyntaxToken Keyword, int Arity)>? ordinaryIndexers = null;
        List<(TypeDeclarationSyntax Owner, SyntaxToken Member)>? ordinaryEvents = null;
        List<(TypeDeclarationSyntax Owner, SyntaxToken Member)>? ordinaryFields = null;
        List<(TypeDeclarationSyntax Owner, SyntaxToken Identifier, int Arity)>? constructors = null;
        List<ConstructorDeclarationSyntax>? staticConstructors = null;
        bool staticConstructorsOverflow = false;
        List<(TypeDeclarationSyntax Owner, int Arity)>? primaryConstructors = null;
        List<(TypeDeclarationSyntax Owner, SyntaxToken Member)>? nestedTypes = null;
        List<(TypeDeclarationSyntax Owner, SyntaxToken Member)>? genericNestedTypes = null;
        List<(SyntaxNode Declaration, SyntaxToken Identifier)>? namespaceTypes = null;
        foreach (SyntaxNode declaration in root.DescendantNodes(
            descendIntoChildren: node => node is not (BaseMethodDeclarationSyntax or
                BasePropertyDeclarationSyntax or BaseFieldDeclarationSyntax)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (declaration is ExternAliasDirectiveSyntax alias)
            {
                if ((externAliases?.Count ?? 0) < MaxDeclarations) (externAliases ??= new()).Add(alias);
                else externAliasesOverflow = true;
                continue;
            }

            if (declaration is UsingDirectiveSyntax { Alias: not null } usingAlias)
            {
                if ((usingAliases?.Count ?? 0) < MaxDeclarations) (usingAliases ??= new()).Add(usingAlias);
                continue;
            }

            if (declaration is BaseNamespaceDeclarationSyntax scope)
            {
                if ((namespaces?.Count ?? 0) < MaxDeclarations) (namespaces ??= new()).Add(scope);
                continue;
            }

            if (declaration is OperatorDeclarationSyntax op)
            {
                // Keep the existing declaration budget/order; operators occupy only spare rows.
                if (operators.Count < MaxDeclarations) operators.Add(op);
                else operatorsOverflow = true;
                continue;
            }

            if (declaration is DestructorDeclarationSyntax finalizer)
            {
                if ((finalizers?.Count ?? 0) < MaxDeclarations) (finalizers ??= new()).Add(finalizer);
                else finalizersOverflow = true;
                continue;
            }

            if (declaration is ConversionOperatorDeclarationSyntax conversion)
            {
                if ((conversions?.Count ?? 0) < MaxDeclarations) (conversions ??= new()).Add(conversion);
                else conversionsOverflow = true;
                continue;
            }

            if (declaration is EnumMemberDeclarationSyntax member)
            {
                if ((enumMembers?.Count ?? 0) < MaxDeclarations) (enumMembers ??= new()).Add(member);
                continue;
            }

            if (declaration is BaseFieldDeclarationSyntax field)
            {
                if (field.Declaration.Variables.Count == 0) continue;
                // Build each row from the shared declaration prefix plus that exact identifier:
                // never include a sibling field name, initializer or fixed-buffer expression.
                string prefix = Signature(field, field.Declaration.Variables[0].SpanStart, redactMemberDetails: true);
                foreach (VariableDeclaratorSyntax variable in field.Declaration.Variables)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (field is EventFieldDeclarationSyntax { Parent: TypeDeclarationSyntax fieldEventOwner }
                        && !variable.Identifier.IsMissing)
                        (ordinaryEvents ??= new()).Add((fieldEventOwner, variable.Identifier));
                    else if (field is FieldDeclarationSyntax { Parent: TypeDeclarationSyntax fieldOwner }
                        && !variable.Identifier.IsMissing)
                        (ordinaryFields ??= new()).Add((fieldOwner, variable.Identifier));
                    Add(variable.Identifier, prefix + " " + variable.Identifier.Text);
                    if (result.Count == MaxDeclarations) return result;
                }
                continue;
            }

            if (declaration is TypeDeclarationSyntax { ParameterList: { } primaryList } primaryOwner)
                (primaryConstructors ??= new()).Add((primaryOwner, primaryList.Parameters.Count));

            if (declaration is RecordDeclarationSyntax { ParameterList: { } parameters } record)
            {
                foreach (ParameterSyntax parameter in parameters.Parameters)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((recordParameters?.Count ?? 0) == MaxDeclarations) break;
                    if (!record.Identifier.IsMissing && !parameter.Identifier.IsMissing
                        && record.Identifier.Span.Length + 1 + parameter.Identifier.Span.Length <= MaxSignatureCharacters)
                        (recordParameters ??= new()).Add((record.Identifier, parameter.Identifier));
                }
            }

            if (!primaryParametersOverflow
                && declaration is TypeDeclarationSyntax { ParameterList: { } parametersList } primaryType
                && primaryType is (ClassDeclarationSyntax or StructDeclarationSyntax))
            {
                foreach (ParameterSyntax parameter in parametersList.Parameters)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((primaryParameters?.Count ?? 0) == MaxDeclarations)
                    {
                        primaryParametersOverflow = true;
                        break;
                    }
                    if (!parameter.Identifier.IsMissing)
                        (primaryParameters ??= new()).Add((primaryType, parameter.Identifier));
                }
            }

            if (!typeParametersOverflow && declaration is TypeDeclarationSyntax { TypeParameterList: { } parametersOfType } parameterOwner)
            {
                foreach (TypeParameterSyntax parameter in parametersOfType.Parameters)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((typeParameters?.Count ?? 0) == MaxDeclarations)
                    {
                        typeParametersOverflow = true;
                        break;
                    }
                    if (!parameter.Identifier.IsMissing)
                        (typeParameters ??= new()).Add((parameterOwner, parameter.Identifier));
                }
            }

            if (declaration is MethodDeclarationSyntax
                { Parent: TypeDeclarationSyntax, ExplicitInterfaceSpecifier: null, TypeParameterList: not null } genericMethod)
                (genericMethods ??= new()).Add(genericMethod);

            if (declaration is MethodDeclarationSyntax { Parent: TypeDeclarationSyntax } owner)
                (localFunctionOwners ??= new()).Add(owner);

            // Keep the ordinary type-name and instance constructor locations.
            // Separately collect static candidates before generic row admission
            // so a malformed declaration with this owner can prevent a guess.
            if (declaration is ConstructorDeclarationSyntax { Parent: TypeDeclarationSyntax } staticCandidate
                && staticCandidate.Modifiers.Any(SyntaxKind.StaticKeyword))
            {
                if ((staticConstructors?.Count ?? 0) < MaxDeclarations) (staticConstructors ??= new()).Add(staticCandidate);
                else staticConstructorsOverflow = true;
            }

            (SyntaxToken identifier, int end) = declaration switch
            {
                BaseTypeDeclarationSyntax type => (type.Identifier, type.OpenBraceToken.RawKind != 0
                    ? type.OpenBraceToken.SpanStart : type.Span.End),
                MethodDeclarationSyntax method => (method.Identifier,
                    method.Body?.SpanStart ?? method.ExpressionBody?.SpanStart ?? method.SemicolonToken.SpanStart),
                ConstructorDeclarationSyntax constructor => (constructor.Identifier,
                    constructor.Body?.SpanStart ?? constructor.ExpressionBody?.SpanStart ??
                    constructor.SemicolonToken.SpanStart),
                DelegateDeclarationSyntax @delegate => (@delegate.Identifier, @delegate.SemicolonToken.SpanStart),
                PropertyDeclarationSyntax property => (property.Identifier,
                    property.AccessorList?.SpanStart ?? property.ExpressionBody?.SpanStart ?? property.SemicolonToken.SpanStart),
                IndexerDeclarationSyntax indexer => (indexer.ThisKeyword,
                    indexer.AccessorList?.SpanStart ?? indexer.ExpressionBody?.SpanStart ?? indexer.SemicolonToken.SpanStart),
                EventDeclarationSyntax @event => (@event.Identifier, @event.AccessorList?.SpanStart ?? -1),
                _ => default
            };
            if (identifier.RawKind == 0 || identifier.IsMissing || end <= declaration.SpanStart) continue;
            ExplicitInterfaceSpecifierSyntax? interfaceScope = declaration switch
            {
                MethodDeclarationSyntax method => method.ExplicitInterfaceSpecifier,
                PropertyDeclarationSyntax property => property.ExplicitInterfaceSpecifier,
                IndexerDeclarationSyntax indexer => indexer.ExplicitInterfaceSpecifier,
                EventDeclarationSyntax @event => @event.ExplicitInterfaceSpecifier,
                _ => null
            };
            if (interfaceScope is not null && declaration.Parent is TypeDeclarationSyntax explicitOwner)
                (explicitMembers ??= new()).Add((explicitOwner, interfaceScope, identifier, declaration is IndexerDeclarationSyntax));

            if (declaration is MethodDeclarationSyntax { ExplicitInterfaceSpecifier: null, Parent: TypeDeclarationSyntax methodOwner })
                (ordinaryMethods ??= new()).Add((methodOwner, identifier));
            if (declaration is ConstructorDeclarationSyntax { Parent: TypeDeclarationSyntax constructorOwner } constructorDeclaration
                && !constructorDeclaration.Modifiers.Any(SyntaxKind.StaticKeyword)
                && identifier.ValueText == constructorOwner.Identifier.ValueText)
                (constructors ??= new()).Add((constructorOwner, identifier, constructorDeclaration.ParameterList.Parameters.Count));
            if (declaration is PropertyDeclarationSyntax { ExplicitInterfaceSpecifier: null, Parent: TypeDeclarationSyntax propertyOwner })
                (ordinaryProperties ??= new()).Add((propertyOwner, identifier));

            if (declaration is IndexerDeclarationSyntax { ExplicitInterfaceSpecifier: null,
                    Parent: TypeDeclarationSyntax indexerOwner } ordinaryIndexer
                && ordinaryIndexer.ParameterList.Parameters.Count > 0)
                (ordinaryIndexers ??= new()).Add((indexerOwner, identifier, ordinaryIndexer.ParameterList.Parameters.Count));

            if (declaration is EventDeclarationSyntax { ExplicitInterfaceSpecifier: null, Parent: TypeDeclarationSyntax accessorEventOwner })
                (ordinaryEvents ??= new()).Add((accessorEventOwner, identifier));

            if (declaration.Parent is TypeDeclarationSyntax containingType
                && declaration is (BaseTypeDeclarationSyntax or DelegateDeclarationSyntax))
            {
                if (ReadDeclaredTypeArity(declaration) == 0)
                    (nestedTypes ??= new()).Add((containingType, identifier));
                else
                    (genericNestedTypes ??= new()).Add((containingType, identifier));
            }

            if (declaration.Parent is (CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                && declaration is (BaseTypeDeclarationSyntax or DelegateDeclarationSyntax))
                (namespaceTypes ??= new()).Add((declaration, identifier));

            Add(identifier, Signature(declaration, end, redactMemberDetails: declaration is BasePropertyDeclarationSyntax),
                declaration is IndexerDeclarationSyntax ? "this[]" : null);
            if (result.Count == MaxDeclarations) break;
        }
        foreach (OperatorDeclarationSyntax op in operators)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Count == MaxDeclarations) break;
            int end = op.Body?.SpanStart ?? op.ExpressionBody?.SpanStart ?? op.SemicolonToken.SpanStart;
            if (op.OperatorToken.IsMissing || end <= op.OperatorToken.SpanStart) continue;
            string name = op.CheckedKeyword.RawKind == 0
                ? "operator " + op.OperatorToken.Text : "operator checked " + op.OperatorToken.Text;
            Add(op.OperatorToken, Signature(op, end, redactMemberDetails: true), name);
        }
        if (enumMembers != null)
        {
            foreach (EnumMemberDeclarationSyntax member in enumMembers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                if (member.Parent is not EnumDeclarationSyntax owner || owner.Identifier.IsMissing
                    || member.Identifier.IsMissing
                    || owner.Identifier.Span.Length + 1 + member.Identifier.Span.Length > MaxSignatureCharacters)
                    continue;
                // Keep the older declarations and operators first. Qualifying members
                // also prevents identifier-only CALLS heuristics from using enum values.
                Add(member.Identifier, owner.Identifier.Text + "." + member.Identifier.Text,
                    owner.Identifier.ValueText + "." + member.Identifier.ValueText);
            }
        }
        if (conversions != null)
        {
            foreach (ConversionOperatorDeclarationSyntax conversion in conversions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                SyntaxToken target = conversion.Type.GetFirstToken();
                int end = conversion.Body?.SpanStart ?? conversion.ExpressionBody?.SpanStart ?? conversion.SemicolonToken.SpanStart;
                if (target.RawKind == 0 || target.IsMissing || end <= target.SpanStart
                    || conversion.Type.Span.Length > MaxSignatureCharacters
                    || conversion.ImplicitOrExplicitKeyword.IsMissing) continue;
                string prefix = conversion.ImplicitOrExplicitKeyword.ValueText + " operator "
                    + (conversion.CheckedKeyword.RawKind == 0 ? "" : "checked ");
                string type = string.Join(' ', conversion.Type.DescendantTokens().Select(token => token.Text));
                if (type.Length == 0 || type.Length + prefix.Length > MaxSignatureCharacters) continue;
                // This is a declared syntax target, not a resolved type or a call-site inference.
                Add(target, Signature(conversion, end, redactMemberDetails: true), prefix + type);
            }
        }
        if (recordParameters is not null)
        {
            foreach (var (record, parameter) in recordParameters)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                // This is a declared positional parameter, not a claim about a
                // compiler-generated property or semantic visibility. A qualified
                // name cannot enter the older identifier-only CALLS heuristics.
                Add(parameter, record.Text + "." + parameter.Text,
                    record.ValueText + "." + parameter.ValueText);
            }
        }
        if (result.Count < MaxDeclarations && localFunctionOwners is not null)
        {
            // Collect the complete bounded candidate set before emission. Otherwise
            // an overload or a disjoint block encountered after the cap could make
            // an already emitted display identity ambiguous.
            var locations = new List<(MethodDeclarationSyntax Method, LocalFunctionStatementSyntax Local, string Name, string Label)>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            bool overflow = false;
            foreach (MethodDeclarationSyntax method in localFunctionOwners)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (method.Body is not { } body) continue;
                string? prefix = DeclaredOwnerPrefix(method, useTokenText: false);
                string? labelPrefix = DeclaredOwnerPrefix(method, useTokenText: true);
                if (prefix is null || labelPrefix is null) continue;
                foreach (SyntaxNode node in body.DescendantNodes(
                    descendIntoChildren: child => child is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (node is not LocalFunctionStatementSyntax { Identifier.IsMissing: false } local) continue;
                    if (locations.Count == MaxDeclarations) { overflow = true; break; }
                    string name = prefix + "." + local.Identifier.ValueText;
                    string label = labelPrefix + "." + local.Identifier.Text;
                    locations.Add((method, local, name, label));
                    counts[name] = counts.GetValueOrDefault(name) + 1;
                }
                if (overflow) break;
            }
            if (!overflow)
            {
                foreach (var (method, local, name, label) in locations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (result.Count == MaxDeclarations) break;
                    if (counts[name] != 1 || name.Length > MaxSignatureCharacters || label.Length > MaxSignatureCharacters)
                        continue;
                    Add(local.Identifier, label, name);
                    if (local.Body is { } nested && method.ExplicitInterfaceSpecifier is null)
                        (nestedLocalRoots ??= new()).Add((method, nested, name, label));
                }
            }
        }
        if (finalizers is not null)
        {
            foreach (DestructorDeclarationSyntax finalizer in finalizers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                SyntaxToken identifier = finalizer.Identifier;
                int end = finalizer.Body?.SpanStart ?? finalizer.ExpressionBody?.SpanStart ?? finalizer.SemicolonToken.SpanStart;
                if (identifier.IsMissing || finalizer.TildeToken.IsMissing || end <= identifier.SpanStart
                    || identifier.Span.Length + 3 > MaxSignatureCharacters) continue;
                // Keep earlier rows, and give the finalizer an identity distinct from its constructor and type.
                Add(identifier, "~" + identifier.Text + "()", "~" + identifier.ValueText);
            }
        }
        if (namespaces is not null)
        {
            foreach (BaseNamespaceDeclarationSyntax scope in namespaces)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                const string prefix = "namespace ";
                SyntaxToken identifier = scope.Name.GetFirstToken();
                if (identifier.RawKind == 0 || identifier.IsMissing
                    || !TryReadNamespaceNames(scope, MaxSignatureCharacters - prefix.Length, out var names))
                    continue;

                // Qualified namespace declarations are navigable, not callable
                // symbols. The name token can start below the namespace keyword.
                Add(identifier, prefix + names.Label, prefix + names.Name);
            }
        }
        if (usingAliases is not null)
        {
            foreach (UsingDirectiveSyntax directive in usingAliases)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                SyntaxToken identifier = directive.Alias!.Name.Identifier;
                string prefix = directive.GlobalKeyword.RawKind == 0 ? "using alias " : "global using alias ";
                string displayName = identifier.Text;
                string canonicalName = identifier.ValueText;
                if (directive.Parent is BaseNamespaceDeclarationSyntax scope)
                {
                    if (!TryReadNamespaceNames(scope, MaxSignatureCharacters - prefix.Length, out var names)) continue;
                    displayName = names.Label + "." + displayName;
                    canonicalName = names.Name + "." + canonicalName;
                }
                if (identifier.IsMissing || prefix.Length + displayName.Length > MaxSignatureCharacters
                    || prefix.Length + canonicalName.Length > MaxSignatureCharacters) continue;

                // This is the alias declaration, not a resolved target or a callable symbol.
                Add(identifier, prefix + displayName, prefix + canonicalName);
            }
        }
        if (result.Count < MaxDeclarations && !primaryParametersOverflow && primaryParameters is not null)
        {
            const string prefix = "primary parameter ";
            var locations = new List<(SyntaxToken Parameter, string Name, string Label)>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (owner, parameter) in primaryParameters)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int remaining = MaxSignatureCharacters - prefix.Length - parameter.Span.Length - 1;
                if (remaining <= 0 || !TryReadPrimaryOwner(owner, remaining, out var type)) continue;
                string name = prefix + type.Name + "." + parameter.ValueText;
                string label = prefix + type.Label + "." + parameter.Text;
                if (name.Length > MaxSignatureCharacters || label.Length > MaxSignatureCharacters) continue;
                locations.Add((parameter, name, label));
                counts[name] = counts.GetValueOrDefault(name) + 1;
            }
            foreach (var (parameter, name, label) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                // This is a declared parameter, not a field, property or CALLS candidate.
                if (counts[name] == 1) Add(parameter, label, name);
            }
        }
        if (result.Count < MaxDeclarations && explicitMembers is not null)
        {
            const string prefix = "explicit interface ";
            var locations = new List<(SyntaxToken Member, string Name, string Label)>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (owner, scope, member, indexer) in explicitMembers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int remaining = MaxSignatureCharacters - prefix.Length - member.Span.Length - (indexer ? 4 : 2);
                if (remaining <= 0 || scope.Name.Span.Length > remaining
                    || !TryReadPrimaryOwner(owner, remaining, out var type)) continue;

                string interfaceName = string.Concat(scope.Name.DescendantTokens().Select(token => token.ValueText));
                string interfaceLabel = string.Concat(scope.Name.DescendantTokens().Select(token => token.Text));
                string name = prefix + type.Name + "." + interfaceName + "." + (indexer ? "this[]" : member.ValueText);
                string label = prefix + type.Label + "." + interfaceLabel + "." + (indexer ? "this[]" : member.Text);
                if (name.Length > MaxSignatureCharacters || label.Length > MaxSignatureCharacters) continue;

                locations.Add((member, name, label));
                counts[name] = counts.GetValueOrDefault(name) + 1;
            }

            // This supplementary syntax identity is for navigation only. Preserve
            // older rows and omit overloads where the literal cannot choose a target.
            foreach (var (member, name, label) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                if (counts[name] == 1) Add(member, label, name);
            }
        }
        if (result.Count < MaxDeclarations && ordinaryMethods is not null)
            AddSharedOwnerLocations(ordinaryMethods, "method ");
        if (result.Count < MaxDeclarations && !typeParametersOverflow && typeParameters is not null)
        {
            const string prefix = "type parameter ";
            var locations = new List<(SyntaxToken Parameter, string Name, string Label)>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (owner, parameter) in typeParameters)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int remaining = MaxSignatureCharacters - prefix.Length - parameter.ValueText.Length - 1;
                if (remaining <= 0 || !TryReadPrimaryOwner(owner, remaining, out var type)) continue;
                string name = prefix + type.Name + "." + parameter.ValueText;
                string label = prefix + type.Label + "." + parameter.Text;
                if (name.Length > MaxSignatureCharacters) continue;
                counts[name] = counts.GetValueOrDefault(name) + 1;
                if (label.Length <= MaxSignatureCharacters) locations.Add((parameter, name, label));
            }

            // Do not infer the meaning of a constraint, the type of a parameter or a
            // single destination for a recurring partial declaration.
            foreach (var (parameter, name, label) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                if (counts[name] == 1) Add(parameter, label, name);
            }
        }
        if (result.Count < MaxDeclarations && genericMethods is not null)
        {
            const string prefix = "method type parameter ";
            var locations = new List<(MethodDeclarationSyntax Method, string Name, string Label)>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (MethodDeclarationSyntax method in genericMethods)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int arity = method.TypeParameterList!.Parameters.Count;
                if (method.Identifier.IsMissing || arity == 0) continue;
                // The old method rows already bound this list. Decline the supplemental
                // projection when an unrepresentable owner could hide a second location.
                if (!TryReadPrimaryOwner((TypeDeclarationSyntax)method.Parent!, MaxSignatureCharacters, out var owner))
                    return result;
                if (arity >= MaxSignatureCharacters) continue;

                string suffix = "<" + new string(',', arity - 1) + ">";
                string name = prefix + owner.Name + "." + method.Identifier.ValueText + suffix;
                if (name.Length >= MaxSignatureCharacters - 1) continue;
                string label = prefix + owner.Label + "." + method.Identifier.Text + suffix;
                counts[name] = counts.GetValueOrDefault(name) + 1;
                if (label.Length < MaxSignatureCharacters - 1) locations.Add((method, name, label));
            }

            // Overloads and partial definitions may even spell their parameters
            // differently. An owner/method/arity with multiple locations is ambiguous.
            foreach (var (method, name, label) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (counts[name] != 1) continue;
                var parameters = method.TypeParameterList!.Parameters;
                var distinct = new HashSet<string>(StringComparer.Ordinal);
                var duplicates = new HashSet<string>(StringComparer.Ordinal);
                foreach (TypeParameterSyntax parameter in parameters)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!distinct.Add(parameter.Identifier.ValueText)) duplicates.Add(parameter.Identifier.ValueText);
                }
                foreach (TypeParameterSyntax parameter in parameters)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (result.Count == MaxDeclarations) return result;
                    SyntaxToken identifier = parameter.Identifier;
                    if (identifier.IsMissing || duplicates.Contains(identifier.ValueText)
                        || name.Length + 1 + identifier.ValueText.Length > MaxSignatureCharacters
                        || label.Length + 1 + identifier.Text.Length > MaxSignatureCharacters)
                        continue;
                    Add(identifier, label + "." + identifier.Text, name + "." + identifier.ValueText);
                }
            }
        }
        if (result.Count < MaxDeclarations && !externAliasesOverflow && externAliases is not null)
        {
            const string prefix = "extern alias ";
            var locations = new List<(SyntaxToken Identifier, string Name, string Label)>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (ExternAliasDirectiveSyntax directive in externAliases)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SyntaxToken identifier = directive.Identifier;
                if (identifier.IsMissing || directive.ContainsDiagnostics
                    || directive.Parent is not (CompilationUnitSyntax or BaseNamespaceDeclarationSyntax))
                    continue;

                string name = prefix + identifier.ValueText;
                string label = prefix + identifier.Text;
                if (directive.Parent is BaseNamespaceDeclarationSyntax scope)
                {
                    // A spelling too large to qualify may normalize to an
                    // existing declaration, so do not project uncertain aliases.
                    if (!TryReadNamespaceNames(scope, MaxSignatureCharacters - prefix.Length, out var owner))
                        return result;
                    name = prefix + owner.Name + "." + identifier.ValueText;
                    label = prefix + owner.Label + "." + identifier.Text;
                }
                if (name.Length > MaxSignatureCharacters) continue;

                // An overlong display spelling can still conflict with a shorter
                // spelling of the same identifier. Count it before applying the label cap.
                counts[name] = counts.GetValueOrDefault(name) + 1;
                if (label.Length <= MaxSignatureCharacters) locations.Add((identifier, name, label));
            }

            // Repeated namespace blocks can name different references with the same
            // alias. Never give either location the ambiguous qualified symbol.
            foreach (var (identifier, name, label) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                if (counts[name] == 1) Add(identifier, label, name);
            }
        }
        if (result.Count < MaxDeclarations && ordinaryProperties is not null)
            AddSharedOwnerLocations(ordinaryProperties, "property ");
        if (result.Count < MaxDeclarations && ordinaryEvents is not null)
            AddSharedOwnerLocations(ordinaryEvents, "event ");
        if (result.Count < MaxDeclarations && ordinaryFields is not null)
            AddSharedOwnerLocations(ordinaryFields, "field ");
        if (result.Count < MaxDeclarations && nestedTypes is not null)
            AddSharedOwnerLocations(nestedTypes, "nested type ");
        if (result.Count < MaxDeclarations && genericNestedTypes is not null)
            AddSharedOwnerLocations(genericNestedTypes, "nested type ", includeGenericArity: true);
        if (result.Count < MaxDeclarations && enumMembers is not null)
            AddSharedEnumValueLocations(enumMembers);
        if (result.Count < MaxDeclarations && namespaceTypes is not null)
            AddSharedNamespaceTypeLocations(namespaceTypes);
        if (result.Count < MaxDeclarations && constructors is not null)
            AddQualifiedConstructors(constructors);
        if (result.Count < MaxDeclarations && localFunctionOwners is not null && nestedLocalRoots is not null)
            AddNestedLocalLocations(localFunctionOwners, nestedLocalRoots);
        if (result.Count < MaxDeclarations && ordinaryIndexers is not null)
            AddQualifiedIndexers(ordinaryIndexers);
        if (result.Count < MaxDeclarations && constructors is not null)
            AddConstructorLocalLocations(constructors);
        if (result.Count < MaxDeclarations && ordinaryProperties is not null)
            AddNamedAccessorLocalLocations(ordinaryProperties, events: false);
        List<(OperatorDeclarationSyntax Declaration, string Name, string Label)>? uniqueOperatorBodies = null;
        if (result.Count < MaxDeclarations && !operatorsOverflow && operators.Count != 0)
            AddQualifiedOperators();
        if (result.Count < MaxDeclarations && ordinaryIndexers is not null)
            AddIndexerLocalLocations(ordinaryIndexers);
        if (result.Count < MaxDeclarations && ordinaryEvents is not null)
            AddNamedAccessorLocalLocations(ordinaryEvents, events: true);
        if (result.Count < MaxDeclarations && uniqueOperatorBodies is not null)
            AddOperatorLocalLocations(uniqueOperatorBodies);
        List<(BlockSyntax Body, string Name, string Label)>? conversionLocalBodies = null;
        if (result.Count < MaxDeclarations && !conversionsOverflow && conversions is not null)
            AddQualifiedConversions(conversions);
        if (result.Count < MaxDeclarations && !finalizersOverflow && finalizers is not null)
            AddQualifiedFinalizers(finalizers);
        if (result.Count < MaxDeclarations && conversionLocalBodies is not null)
            AddBoundLocalLocations(conversionLocalBodies, "conversion local ");
        List<(BlockSyntax Body, string Name, string Label)>? staticLocalBodies = null;
        if (result.Count < MaxDeclarations && !staticConstructorsOverflow && staticConstructors is not null)
            AddQualifiedStaticConstructors(staticConstructors);
        if (result.Count < MaxDeclarations && root is CompilationUnitSyntax compilation)
            AddTopLevelLocalFunctions(compilation);
        if (result.Count < MaxDeclarations && staticLocalBodies is not null)
        {
            var nestedStaticBodies = new List<(BlockSyntax Body, string Name, string Label)>();
            AddBoundLocalLocations(staticLocalBodies, "static constructor local ", nestedStaticBodies);
            // Append only after the direct locations, never promote a nested
            // declaration past an ambiguous or otherwise unadmitted parent.
            if (result.Count < MaxDeclarations && nestedStaticBodies.Count > 0)
                AddBoundLocalLocations(nestedStaticBodies, string.Empty);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return result;

        void AddTopLevelLocalFunctions(CompilationUnitSyntax compilation)
        {
            const string prefix = "top-level local ";
            const int maximumNameLength = 256;
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var locations = new List<(SyntaxToken Identifier, string Name, string Label)>();
            foreach (MemberDeclarationSyntax member in compilation.Members)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Do not infer the generated Program type or descend into nested blocks,
                // other local functions, lambdas, class members or scripts.
                if (member is not GlobalStatementSyntax
                    { Statement: LocalFunctionStatementSyntax { Identifier.IsMissing: false } local })
                    continue;
                if (locations.Count == MaxDeclarations) return; // Cannot prove uniqueness from truncated evidence.
                SyntaxToken identifier = local.Identifier;
                string name = prefix + identifier.ValueText;
                string label = prefix + identifier.Text;
                if (name.Length > maximumNameLength) continue;
                counts[name] = counts.GetValueOrDefault(name) + 1;
                locations.Add((identifier, name, label));
            }

            foreach (var (identifier, name, label) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                if (counts[name] == 1 && label.Length <= MaxSignatureCharacters) Add(identifier, label, name);
            }
        }

        void AddQualifiedStaticConstructors(List<ConstructorDeclarationSyntax> declarations)
        {
            const string prefix = "static constructor ";
            const int maximumNameLength = 256;
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var locations = new List<(ConstructorDeclarationSyntax Declaration, string Name, string Label)>();
            foreach (ConstructorDeclarationSyntax declaration in declarations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (declaration.Parent is not TypeDeclarationSyntax owner
                    || !TryReadPrimaryOwner(owner, maximumNameLength - prefix.Length, out var type))
                    return; // An unrepresentable competing owner cannot establish a unique alias.
                string name = prefix + type.Name;
                counts[name] = counts.GetValueOrDefault(name) + 1;

                // This is a named source location, not evidence of execution
                // or language-level binding. Only admit an ordinary complete
                // static initializer; malformed competitors still count above.
                if (owner is not (ClassDeclarationSyntax or StructDeclarationSyntax or RecordDeclarationSyntax)
                    || declaration.Modifiers.Count != 1
                    || declaration.Identifier.IsMissing || declaration.Identifier.ValueText != owner.Identifier.ValueText
                    || declaration.Initializer != null || declaration.ParameterList.Parameters.Count != 0
                    || declaration.ParameterList.OpenParenToken.IsMissing || declaration.ParameterList.CloseParenToken.IsMissing
                    || declaration.ContainsDiagnostics
                    || (declaration.Body is not { OpenBraceToken.IsMissing: false, CloseBraceToken.IsMissing: false }
                        && (declaration.ExpressionBody is null || declaration.SemicolonToken.IsMissing)))
                    continue;

                locations.Add((declaration, name, prefix + type.Label));
            }

            foreach (var (declaration, name, label) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) return;
                if (counts[name] != 1) continue;
                Add(declaration.Identifier, label, name);
                // Only an already-admitted unique initializer can own a local.
                if (declaration.Body is { } body)
                    (staticLocalBodies ??= new()).Add((body, name[prefix.Length..], label[prefix.Length..]));
            }
        }

        void AddQualifiedFinalizers(List<DestructorDeclarationSyntax> declarations)
        {
            const string prefix = "finalizer ";
            const string localPrefix = "finalizer local ";
            const int maximumNameLength = 256;
            var locations = new List<(DestructorDeclarationSyntax Declaration, string Name, string Label)>();
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (DestructorDeclarationSyntax declaration in declarations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (declaration.Parent is not TypeDeclarationSyntax owner
                    || (owner is not ClassDeclarationSyntax
                        && (owner is not RecordDeclarationSyntax record || record.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword)))
                    || declaration.Identifier.IsMissing || declaration.TildeToken.IsMissing || owner.Identifier.IsMissing
                    || declaration.Identifier.ValueText != owner.Identifier.ValueText
                    || declaration.ParameterList.OpenParenToken.IsMissing || declaration.ParameterList.CloseParenToken.IsMissing
                    || declaration.ParameterList.Parameters.Count != 0)
                    continue;
                if (!TryReadPrimaryOwner(owner, maximumNameLength - prefix.Length, out var type))
                    return; // No uniqueness claim with an unrepresentable competing owner.
                string name = prefix + type.Name;
                counts[name] = counts.GetValueOrDefault(name) + 1;
                locations.Add((declaration, name, prefix + type.Label));
            }

            foreach (var (declaration, name, label) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) return;
                if (counts[name] != 1 || declaration.Body is null && declaration.ExpressionBody is null) continue;
                Add(declaration.Identifier, label, name);
            }

            var locals = new List<(SyntaxToken Identifier, string Name, string Label)>();
            var localCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int candidates = 0;
            foreach (var (declaration, name, label) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (counts[name] != 1 || declaration.Body is not { } body) continue;
                string scope = localPrefix + name[prefix.Length..] + ".";
                string displayScope = localPrefix + label[prefix.Length..] + ".";
                foreach (SyntaxNode node in body.DescendantNodes(
                    descendIntoChildren: child => child is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (node is not LocalFunctionStatementSyntax { Identifier.IsMissing: false } local) continue;
                    if (++candidates > MaxDeclarations) return;
                    string candidate = scope + local.Identifier.ValueText;
                    if (candidate.Length > maximumNameLength) continue;
                    localCounts[candidate] = localCounts.GetValueOrDefault(candidate) + 1;
                    string display = displayScope + local.Identifier.Text;
                    if (display.Length <= MaxSignatureCharacters) locals.Add((local.Identifier, candidate, display));
                }
            }

            foreach (var (identifier, name, label) in locals)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                if (localCounts[name] == 1) Add(identifier, label, name);
            }
        }

        void AddQualifiedConversions(List<ConversionOperatorDeclarationSyntax> declarations)
        {
            const string separator = " -> ";
            const int maximumNameLength = 256;
            var locations = new List<(ConversionOperatorDeclarationSyntax Conversion, SyntaxToken Token, string Name, string Label, string Bare)>();
            // Saved Symbols compares text case-insensitively. Never introduce
            // two navigable aliases its exact-match list cannot distinguish.
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var bareCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (ConversionOperatorDeclarationSyntax conversion in declarations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SyntaxToken token = conversion.Type.GetFirstToken();
                if (conversion.Parent is not TypeDeclarationSyntax owner || token.RawKind == 0 || token.IsMissing
                    || conversion.ImplicitOrExplicitKeyword.IsMissing
                    || conversion.ParameterList.OpenParenToken.IsMissing || conversion.ParameterList.CloseParenToken.IsMissing
                    || conversion.ParameterList.Parameters.Count != 1
                    || conversion.Type.Span.Length > MaxSignatureCharacters) continue;

                string prefix = conversion.ImplicitOrExplicitKeyword.ValueText + " operator "
                    + (conversion.CheckedKeyword.RawKind == 0 ? "" : "checked ");
                SyntaxToken[] target = conversion.Type.DescendantTokens().ToArray();
                string targetName = string.Join(' ', target.Select(t => t.ValueText));
                string targetLabel = string.Join(' ', target.Select(t => t.Text));
                string bare = prefix + targetName;
                bareCounts[bare] = bareCounts.GetValueOrDefault(bare) + 1;
                int remaining = maximumNameLength - prefix.Length - separator.Length - Math.Max(targetName.Length, targetLabel.Length);
                if (remaining <= 0 || !TryReadPrimaryOwner(owner, remaining, out var type))
                    return; // A spelling beyond the bound cannot establish a unique normalized alias.

                string name = prefix + type.Name + separator + targetName;
                string label = prefix + type.Label + separator + targetLabel;
                counts[name] = counts.GetValueOrDefault(name) + 1;
                if (conversion.ExplicitInterfaceSpecifier is null)
                    locations.Add((conversion, token, name, label, bare));
            }

            // Preserve all older declarations. Type spellings are lexical,
            // not inferred bindings; same-owner target overloads are omitted.
            foreach (var (conversion, token, name, label, bare) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                if (counts[name] != 1) continue;
                if (bareCounts[bare] > 1) Add(token, label, name);
                if (!conversion.OperatorKeyword.IsMissing && !conversion.Type.ContainsDiagnostics
                    && conversion.Body is { OpenBraceToken.IsMissing: false, CloseBraceToken.IsMissing: false } body)
                    (conversionLocalBodies ??= new()).Add((body, name, label));
            }
        }

        void AddBoundLocalLocations(List<(BlockSyntax Body, string Name, string Label)> bodies, string prefix,
            List<(BlockSyntax Body, string Name, string Label)>? verifiedChildBodies = null)
        {
            const int maximumNameLength = 256;
            int candidates = 0;
            var locations = new List<(SyntaxToken Identifier, string Name, string Label)>();
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (body, name, label) in bodies)
            {
                foreach (SyntaxNode node in body.DescendantNodes(
                    descendIntoChildren: child => child is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (node is not LocalFunctionStatementSyntax { Identifier.IsMissing: false } local) continue;
                    if (++candidates > MaxDeclarations) return;
                    string candidate = prefix + name + "." + local.Identifier.ValueText;
                    if (candidate.Length > maximumNameLength) continue;
                    counts[candidate] = counts.GetValueOrDefault(candidate) + 1;
                    string display = prefix + label + "." + local.Identifier.Text;
                    if (display.Length <= MaxSignatureCharacters) locations.Add((local.Identifier, candidate, display));
                }
            }
            // Append after older declarations so their budget and order do not change.
            foreach (var (identifier, name, label) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                if (counts[name] != 1) continue;
                Add(identifier, label, name);
                if (verifiedChildBodies is not null && identifier.Parent is LocalFunctionStatementSyntax
                    { ContainsDiagnostics: false, Body: { OpenBraceToken.IsMissing: false, CloseBraceToken.IsMissing: false } childBody })
                    verifiedChildBodies.Add((childBody, name, label));
            }
        }

        void AddQualifiedOperators()
        {
            var locations = new List<(OperatorDeclarationSyntax Declaration, SyntaxToken Token, string Name, string Label,
                string Unqualified)>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var unqualifiedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (OperatorDeclarationSyntax declaration in operators)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SyntaxToken token = declaration.OperatorToken;
                int arity = declaration.ParameterList.Parameters.Count;
                if (declaration.Parent is not TypeDeclarationSyntax owner || token.IsMissing
                    || declaration.ParameterList.OpenParenToken.IsMissing || declaration.ParameterList.CloseParenToken.IsMissing
                    || arity is not (1 or 2)) continue;

                // Operand types and overload binding are deliberately not inferred.
                string prefix = declaration.CheckedKeyword.RawKind == 0 ? "operator " : "operator checked ";
                string suffix = "." + token.Text + (arity == 1 ? "/1" : "/2");
                if (!TryReadPrimaryOwner(owner, MaxSignatureCharacters - prefix.Length - suffix.Length, out var type))
                    return; // A spelling beyond the bound could conceal a normalized duplicate.
                string name = prefix + type.Name + suffix;
                string label = prefix + type.Label + suffix;
                counts[name] = counts.GetValueOrDefault(name) + 1;
                string unqualified = prefix + token.Text;
                unqualifiedCounts[unqualified] = unqualifiedCounts.GetValueOrDefault(unqualified) + 1;
                if (label.Length <= MaxSignatureCharacters) locations.Add((declaration, token, name, label, unqualified));
            }

            // Disambiguate shared short spellings without disturbing existing row IDs.
            foreach (var (declaration, token, name, label, unqualified) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                if (counts[name] != 1) continue;
                if (unqualifiedCounts[unqualified] > 1) Add(token, label, name);
                // Even declarations without a statement body participated above, so
                // a body cannot make an otherwise ambiguous overload navigable.
                if (declaration is { Body: not null, ExplicitInterfaceSpecifier: null })
                    (uniqueOperatorBodies ??= new()).Add((declaration, name, label));
            }
        }

        void AddOperatorLocalLocations(
            List<(OperatorDeclarationSyntax Declaration, string Name, string Label)> bodies)
        {
            const string qualifier = " local";
            const int maximumNameLength = 256;
            var locations = new List<(SyntaxToken Identifier, string Name, string Label)>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            int candidates = 0;
            foreach (var (declaration, name, label) in bodies)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int prefixLength = "operator".Length;
                string canonicalScope = name.Insert(prefixLength, qualifier);
                string displayScope = label.Insert(prefixLength, qualifier);
                foreach (SyntaxNode node in declaration.Body!.DescendantNodes(
                    descendIntoChildren: child => child is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (node is not LocalFunctionStatementSyntax { Identifier.IsMissing: false } local) continue;
                    if (++candidates > MaxDeclarations) return; // Cannot establish uniqueness from a truncated scan.
                    string candidate = canonicalScope + "." + local.Identifier.ValueText;
                    if (candidate.Length > maximumNameLength) continue;
                    counts[candidate] = counts.GetValueOrDefault(candidate) + 1;
                    string display = displayScope + "." + local.Identifier.Text;
                    if (display.Length <= MaxSignatureCharacters) locations.Add((local.Identifier, candidate, display));
                }
            }

            foreach (var (identifier, name, label) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                if (counts[name] == 1) Add(identifier, label, name);
            }
        }

        void AddConstructorLocalLocations(List<(TypeDeclarationSyntax Owner, SyntaxToken Identifier, int Arity)> declarations)
        {
            const string prefix = "constructor local ";
            const int maximumNameLength = 256;
            var constructorCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var bodies = new List<(BlockSyntax Body, string Name, string Label)>();
            if (primaryConstructors is not null)
                foreach (var (owner, arity) in primaryConstructors)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!CountConstructor(owner, arity, out _, out _)) return;
                }
            foreach (var (owner, identifier, arity) in declarations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!CountConstructor(owner, arity, out string name, out string label)) return;
                if (identifier.Parent is ConstructorDeclarationSyntax { Body: { } body })
                    bodies.Add((body, name, label));
            }

            var locations = new List<(SyntaxToken Identifier, string Name, string Label)>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            int candidates = 0;
            foreach (var (body, name, label) in bodies)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // A local cannot resolve an ambiguous constructor, even if an
                // overload's body does not declare a function with that name.
                if (constructorCounts[name] != 1) continue;
                foreach (SyntaxNode node in body.DescendantNodes(
                    descendIntoChildren: child => child is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (node is not LocalFunctionStatementSyntax { Identifier.IsMissing: false } local) continue;
                    if (++candidates > MaxDeclarations) return; // truncated evidence cannot establish uniqueness
                    string candidate = prefix + name + "." + local.Identifier.ValueText;
                    if (candidate.Length > maximumNameLength) continue;
                    counts[candidate] = counts.GetValueOrDefault(candidate) + 1;
                    string display = prefix + label + "." + local.Identifier.Text;
                    if (display.Length <= MaxSignatureCharacters) locations.Add((local.Identifier, candidate, display));
                }
            }

            foreach (var (identifier, name, label) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                if (counts[name] == 1) Add(identifier, label, name);
            }

            bool CountConstructor(TypeDeclarationSyntax owner, int arity, out string name, out string label)
            {
                name = label = string.Empty;
                if (!TryReadPrimaryOwner(owner, MaxSignatureCharacters, out var type)) return false;
                string suffix = "/" + arity.ToString(System.Globalization.CultureInfo.InvariantCulture);
                name = type.Name + suffix;
                label = type.Label + suffix;
                constructorCounts[name] = constructorCounts.GetValueOrDefault(name) + 1;
                return true;
            }
        }

        void AddNamedAccessorLocalLocations(List<(TypeDeclarationSyntax Owner, SyntaxToken Member)> declarations, bool events)
        {
            string prefix = events ? "event local " : "property local ";
            var names = new Dictionary<string, int>(StringComparer.Ordinal);
            var bodies = new List<(AccessorListSyntax Accessors, string Name, string Label)>();
            foreach (var (owner, member) in declarations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryReadPrimaryOwner(owner, MaxSignatureCharacters, out var type)) return;
                string name = prefix + type.Name + "." + member.ValueText;
                // Include even a field event or bodyless declaration in the
                // uniqueness count, without inventing an accessor for it.
                names[name] = names.GetValueOrDefault(name) + 1;
                AccessorListSyntax? accessors = member.Parent switch
                {
                    EventDeclarationSyntax declaration when events => declaration.AccessorList,
                    PropertyDeclarationSyntax declaration when !events => declaration.AccessorList,
                    _ => null
                };
                if (accessors is not null)
                    bodies.Add((accessors, name, prefix + type.Label + "." + member.Text));
            }

            var locations = new List<(SyntaxToken Identifier, string Name, string Label)>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            int candidates = 0;
            foreach (var (bodyAccessors, name, label) in bodies)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (names[name] != 1) continue;
                var accessors = bodyAccessors.Accessors;
                bool ambiguous = events
                    ? accessors.Count(a => a.IsKind(SyntaxKind.AddAccessorDeclaration)) > 1
                        || accessors.Count(a => a.IsKind(SyntaxKind.RemoveAccessorDeclaration)) > 1
                    : accessors.Count(a => a.IsKind(SyntaxKind.GetAccessorDeclaration)) > 1
                        || accessors.Count(a => a.IsKind(SyntaxKind.SetAccessorDeclaration) || a.IsKind(SyntaxKind.InitAccessorDeclaration)) > 1;
                if (ambiguous) continue;

                foreach (AccessorDeclarationSyntax accessor in accessors)
                {
                    bool supported = events
                        ? accessor.Kind() is SyntaxKind.AddAccessorDeclaration or SyntaxKind.RemoveAccessorDeclaration
                        : accessor.Kind() is SyntaxKind.GetAccessorDeclaration or SyntaxKind.SetAccessorDeclaration
                            or SyntaxKind.InitAccessorDeclaration;
                    if (!supported || accessor.Keyword.IsMissing || accessor.Body is not { } body) continue;

                    string scope = name + "." + accessor.Keyword.ValueText;
                    foreach (SyntaxNode node in body.DescendantNodes(
                        descendIntoChildren: child => child is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (node is not LocalFunctionStatementSyntax { Identifier.IsMissing: false } local) continue;
                        if (++candidates > MaxDeclarations) return; // Truncated evidence cannot establish uniqueness.
                        string candidate = scope + "." + local.Identifier.ValueText;
                        if (candidate.Length > 256) continue;
                        counts[candidate] = counts.GetValueOrDefault(candidate) + 1;
                        string display = label + "." + accessor.Keyword.Text + "." + local.Identifier.Text;
                        if (display.Length <= MaxSignatureCharacters)
                            locations.Add((local.Identifier, candidate, display));
                    }
                }
            }

            foreach (var (identifier, name, label) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                if (counts[name] == 1) Add(identifier, label, name);
            }
        }

        void AddIndexerLocalLocations(List<(TypeDeclarationSyntax Owner, SyntaxToken Keyword, int Arity)> declarations)
        {
            const string prefix = "indexer local ";
            const int maximumNameLength = 256;
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var indexers = new List<(IndexerDeclarationSyntax Indexer, string Name, string Label)>();
            foreach (var (owner, keyword, arity) in declarations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryReadPrimaryOwner(owner, MaxSignatureCharacters, out var type)) return;
                string suffix = ".this[]/" + arity.ToString(System.Globalization.CultureInfo.InvariantCulture);
                string name = prefix + type.Name + suffix;
                counts[name] = counts.GetValueOrDefault(name) + 1;
                if (keyword.Parent is IndexerDeclarationSyntax { AccessorList: not null } indexer)
                    indexers.Add((indexer, name, prefix + type.Label + suffix));
            }

            var locations = new List<(SyntaxToken Identifier, string Name, string Label)>();
            var localCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            int candidates = 0;
            foreach (var (indexer, name, label) in indexers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Another declaration with the same owner and arity can hide
                // an overload even when it is expression-bodied or bodyless.
                if (counts[name] != 1) continue;
                var accessors = indexer.AccessorList!.Accessors;
                if (accessors.Count(a => a.IsKind(SyntaxKind.GetAccessorDeclaration)) > 1
                    || accessors.Count(a => a.IsKind(SyntaxKind.SetAccessorDeclaration)) > 1)
                    continue;
                foreach (AccessorDeclarationSyntax accessor in accessors)
                {
                    if (accessor.Keyword.IsMissing || accessor.Body is not { } body
                        || accessor.Kind() is not (SyntaxKind.GetAccessorDeclaration or SyntaxKind.SetAccessorDeclaration))
                        continue;
                    string scope = name + "." + accessor.Keyword.ValueText;
                    foreach (SyntaxNode node in body.DescendantNodes(
                        descendIntoChildren: child => child is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (node is not LocalFunctionStatementSyntax { Identifier.IsMissing: false } local) continue;
                        if (++candidates > MaxDeclarations) return;
                        string candidate = scope + "." + local.Identifier.ValueText;
                        if (candidate.Length > maximumNameLength) continue;
                        localCounts[candidate] = localCounts.GetValueOrDefault(candidate) + 1;
                        string display = label + "." + accessor.Keyword.Text + "." + local.Identifier.Text;
                        if (display.Length <= MaxSignatureCharacters)
                            locations.Add((local.Identifier, candidate, display));
                    }
                }
            }

            foreach (var (identifier, name, label) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                if (localCounts[name] == 1) Add(identifier, label, name);
            }
        }

        void AddQualifiedIndexers(List<(TypeDeclarationSyntax Owner, SyntaxToken Keyword, int Arity)> declarations)
        {
            const string prefix = "indexer ";
            const string member = ".this[]/";
            const int maximumNameLength = 256;
            var locations = new List<(SyntaxToken Keyword, string Name, string Label)>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (owner, keyword, arity) in declarations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string suffix = member + arity.ToString(System.Globalization.CultureInfo.InvariantCulture);
                // Count a canonical duplicate even if its displayed spelling cannot fit.
                if (!TryReadPrimaryOwner(owner, MaxSignatureCharacters, out var type)) return;
                string name = prefix + type.Name + suffix;
                if (name.Length > maximumNameLength) continue;
                counts[name] = counts.GetValueOrDefault(name) + 1;
                string label = prefix + type.Label + suffix;
                if (label.Length <= MaxSignatureCharacters) locations.Add((keyword, name, label));
            }

            // Arity identifies a location only within this source file: do not
            // choose same-arity overloads by type or merge declarations in other files.
            foreach (var (keyword, name, label) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                if (counts[name] == 1) Add(keyword, label, name);
            }
        }

        void AddNestedLocalLocations(List<MethodDeclarationSyntax> methods,
            List<(MethodDeclarationSyntax Method, BlockSyntax Body, string Name, string Label)> roots)
        {
            const int maximumLocalDepth = 4;
            const int maximumNameLength = 256; // The saved symbol browse contract's name bound.
            var ownerCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (MethodDeclarationSyntax method in methods)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (DeclaredOwnerPrefix(method, useTokenText: false) is not { } owner) continue;
                // Even a bodyless/explicit declaration can make this short owner spelling ambiguous.
                ownerCounts[owner] = ownerCounts.GetValueOrDefault(owner) + 1;
            }

            var locations = new List<(SyntaxToken Token, string Name, string Label, int Depth)>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            int candidateCount = 0;
            bool overflow = false;
            foreach (var (method, body, name, label) in roots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Reuse the older scan's unique outer-local rows, so methods
                // without local functions need no additional body traversal.
                if (DeclaredOwnerPrefix(method, useTokenText: false) is not { } owner || ownerCounts[owner] != 1)
                    continue;
                Collect(body, name, label, 2);
                if (overflow) return;
            }

            // Append only: earlier declarations retain their positions, and an ambiguous
            // lexical parent cannot resolve a child merely because only one child has that name.
            foreach (var (identifier, name, label, depth) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                bool unique = true;
                string ancestor = name;
                for (int level = depth; level > 1; level--)
                {
                    if (counts[ancestor] != 1) { unique = false; break; }
                    ancestor = ancestor[..ancestor.LastIndexOf('.')];
                }
                if (unique) Add(identifier, label, name);
            }

            void Collect(BlockSyntax body, string owner, string? displayOwner, int depth)
            {
                foreach (SyntaxNode node in body.DescendantNodes(
                    descendIntoChildren: child => child is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (node is not LocalFunctionStatementSyntax { Identifier.IsMissing: false } local) continue;
                    if (local.Identifier.ValueText.Length >= maximumNameLength - owner.Length) continue;
                    if (candidateCount++ == MaxDeclarations)
                    {
                        // Refuse the new lane rather than treating a truncated scan as unique.
                        overflow = true;
                        return;
                    }
                    string name = owner + "." + local.Identifier.ValueText;
                    counts[name] = counts.GetValueOrDefault(name) + 1;
                    string? label = displayOwner is not null
                        && local.Identifier.Span.Length < MaxSignatureCharacters - displayOwner.Length
                        ? displayOwner + "." + local.Identifier.Text : null;
                    if (label is not null && counts[name] == 1) locations.Add((local.Identifier, name, label, depth));
                    if (depth < maximumLocalDepth && local.Body is { } nested)
                    {
                        Collect(nested, name, label, depth + 1);
                        if (overflow) return;
                    }
                }
            }
        }

        void AddQualifiedConstructors(List<(TypeDeclarationSyntax Owner, SyntaxToken Identifier, int Arity)> declarations)
        {
            const string prefix = "constructor ";
            var locations = new List<(SyntaxToken Identifier, string Name, string Label)>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);

            // Primary constructors may share the same declared arity. Count these
            // slots, but do not add a second location for the primary type header.
            if (primaryConstructors is not null)
                foreach (var (owner, arity) in primaryConstructors)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!TryCount(owner, arity, out _, out _)) return;
                }

            foreach (var (owner, identifier, arity) in declarations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryCount(owner, arity, out string name, out string label)) return;
                locations.Add((identifier, name, label));
            }

            // File-local syntax only: a same-arity overload never gets an
            // alias that would choose its argument types or declaration.
            foreach (var (identifier, name, label) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                if (counts[name] == 1) Add(identifier, label, name);
            }

            bool TryCount(TypeDeclarationSyntax owner, int arity, out string name, out string label)
            {
                string suffix = "/" + arity.ToString(System.Globalization.CultureInfo.InvariantCulture);
                name = label = string.Empty;
                if (!TryReadPrimaryOwner(owner, MaxSignatureCharacters - prefix.Length - suffix.Length, out var type))
                    return false; // Unrepresentable spelling might hide a normalized duplicate.
                name = prefix + type.Name + suffix;
                label = prefix + type.Label + suffix;
                counts[name] = counts.GetValueOrDefault(name) + 1;
                return true;
            }
        }

        void AddSharedNamespaceTypeLocations(List<(SyntaxNode Declaration, SyntaxToken Identifier)> declarations)
        {
            const string prefix = "namespace type ";
            var locations = new List<(SyntaxToken Identifier, string Name, string Label)>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var firstShapes = new Dictionary<string, string>(StringComparer.Ordinal);
            var sharedNames = new HashSet<string>(StringComparer.Ordinal);
            var unqualifiedNames = new HashSet<string>(StringComparer.Ordinal);

            foreach (var (declaration, identifier) in declarations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string leaf = identifier.ValueText;
                int arity = ReadDeclaredTypeArity(declaration);
                int budget = MaxSignatureCharacters - prefix.Length - leaf.Length;
                if (budget <= 0 || arity >= budget)
                {
                    unqualifiedNames.Add(leaf);
                    continue;
                }

                string suffix = arity == 0 ? "" : "<" + new string(',', arity - 1) + ">";
                (string Name, string Label) scope = ("global::", "global::");
                if (declaration.Parent is BaseNamespaceDeclarationSyntax ns)
                {
                    if (!TryReadNamespaceNames(ns, budget - suffix.Length - 1, out var names))
                    {
                        unqualifiedNames.Add(leaf);
                        continue;
                    }
                    scope = (names.Name + ".", names.Label + ".");
                }

                string shape = scope.Name + suffix;
                string name = prefix + scope.Name + leaf + suffix;
                if (name.Length > MaxSignatureCharacters)
                {
                    unqualifiedNames.Add(leaf);
                    continue;
                }

                // Kind is descriptive, not a way to distinguish contradictory declarations
                // of the same namespace, identifier and arity.
                counts[name] = counts.GetValueOrDefault(name) + 1;
                if (!firstShapes.TryAdd(leaf, shape) && firstShapes[leaf] != shape)
                    sharedNames.Add(leaf);
                string kind = declaration switch
                {
                    ClassDeclarationSyntax => "class",
                    InterfaceDeclarationSyntax => "interface",
                    StructDeclarationSyntax => "struct",
                    RecordDeclarationSyntax record when record.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword)
                        => "record struct",
                    RecordDeclarationSyntax => "record",
                    EnumDeclarationSyntax => "enum",
                    DelegateDeclarationSyntax => "delegate",
                    _ => "type"
                };
                string label = kind + " " + scope.Label + identifier.Text + suffix;
                if (label.Length <= MaxSignatureCharacters) locations.Add((identifier, name, label));
            }

            // Append exact locations only when the old bare name can refer to distinct
            // namespace/arity shapes. Never select one of several equivalent declarations.
            foreach (var (identifier, name, label) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                string leaf = identifier.ValueText;
                if (sharedNames.Contains(leaf) && !unqualifiedNames.Contains(leaf) && counts[name] == 1)
                    Add(identifier, label, name);
            }
        }

        void AddSharedEnumValueLocations(List<EnumMemberDeclarationSyntax> members)
        {
            const string prefix = "enum value ";
            var locations = new List<(SyntaxToken Member, string Simple, string Name, string Label)>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var firstOwners = new Dictionary<string, string>(StringComparer.Ordinal);
            var sharedNames = new HashSet<string>(StringComparer.Ordinal);
            var unqualifiedNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (EnumMemberDeclarationSyntax declaration in members)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SyntaxToken member = declaration.Identifier;
                if (declaration.Parent is not EnumDeclarationSyntax owner
                    || owner.Identifier.IsMissing || member.IsMissing) continue;
                string simple = owner.Identifier.ValueText + "." + member.ValueText;
                int remaining = MaxSignatureCharacters - prefix.Length - simple.Length - 1;
                if (remaining <= 0) continue;

                (string Name, string Label) enclosing = (string.Empty, string.Empty);
                if ((owner.Parent is TypeDeclarationSyntax type
                    && !TryReadPrimaryOwner(type, remaining, out enclosing))
                    || (owner.Parent is BaseNamespaceDeclarationSyntax scope
                    && !TryReadNamespaceNames(scope, remaining, out enclosing)))
                {
                    unqualifiedNames.Add(simple);
                    continue;
                }

                string parent = enclosing.Name.Length == 0 ? "" : enclosing.Name + ".";
                string parentLabel = enclosing.Label.Length == 0 ? "" : enclosing.Label + ".";
                string name = prefix + parent + simple;
                string label = prefix + parentLabel + owner.Identifier.Text + "." + member.Text;
                counts[name] = counts.GetValueOrDefault(name) + 1;
                if (!firstOwners.TryAdd(simple, parent) && firstOwners[simple] != parent) sharedNames.Add(simple);
                if (label.Length <= MaxSignatureCharacters) locations.Add((member, simple, name, label));
            }

            // Preserve the short member name. Add a location only when the file contains
            // multiple owners and this exact qualification identifies one declaration.
            foreach (var (member, simple, name, label) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                if (sharedNames.Contains(simple) && !unqualifiedNames.Contains(simple) && counts[name] == 1)
                    Add(member, label, name);
            }
        }

        void AddSharedOwnerLocations(List<(TypeDeclarationSyntax Owner, SyntaxToken Member)> members, string prefix,
            bool includeGenericArity = false)
        {
            var locations = new List<(SyntaxToken Member, string Name, string Label)>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var firstOwners = new Dictionary<string, string>(StringComparer.Ordinal);
            var sharedNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (owner, member) in members)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int arity = includeGenericArity ? ReadDeclaredTypeArity(member.Parent) : 0;
                if (arity >= MaxSignatureCharacters) continue;
                string suffix = arity == 0 ? "" : "<" + new string(',', arity - 1) + ">";
                int remaining = MaxSignatureCharacters - prefix.Length - member.ValueText.Length - suffix.Length - 1;
                if (remaining <= 0 || !TryReadPrimaryOwner(owner, remaining, out var type)) continue;
                string name = prefix + type.Name + "." + member.ValueText + suffix;
                string label = prefix + type.Label + "." + member.Text + suffix;
                if (name.Length > MaxSignatureCharacters) continue;

                counts[name] = counts.GetValueOrDefault(name) + 1;
                // A generic leaf can also be ambiguous between arities within one owner.
                string shape = type.Name + suffix;
                if (!firstOwners.TryAdd(member.ValueText, shape) && firstOwners[member.ValueText] != shape)
                    sharedNames.Add(member.ValueText);
                if (label.Length <= MaxSignatureCharacters) locations.Add((member, name, label));
            }

            // Only disambiguate a simple name shared by multiple owner/arity shapes in this file.
            // Repeated fully qualified declarations never gain an alias that chooses a location arbitrarily.
            foreach (var (member, name, label) in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count == MaxDeclarations) break;
                if (sharedNames.Contains(member.ValueText) && counts[name] == 1) Add(member, label, name);
            }
        }

        void Add(SyntaxToken identifier, string signature, string? name = null)
        {
            if (identifier.RawKind == 0 || identifier.IsMissing) return;
            if (signature.Length > MaxSignatureCharacters)
                signature = signature[..MaxSignatureCharacters] + "…";
            int line = tree.GetLineSpan(identifier.Span, cancellationToken).StartLinePosition.Line + 1;
            result.Add((name ?? identifier.ValueText, signature, line));
        }
    }

    private static int ReadDeclaredTypeArity(SyntaxNode? type) => type switch
    {
        TypeDeclarationSyntax declaration => declaration.TypeParameterList?.Parameters.Count ?? 0,
        DelegateDeclarationSyntax declaration => declaration.TypeParameterList?.Parameters.Count ?? 0,
        _ => 0
    };

    private static bool TryReadNamespaceNames(
        BaseNamespaceDeclarationSyntax scope, int limit, out (string Name, string Label) names)
    {
        names = default;
        var scopes = new Stack<NameSyntax>();
        for (BaseNamespaceDeclarationSyntax? outer = scope; outer is not null;
            outer = outer.Parent as BaseNamespaceDeclarationSyntax)
        {
            if (scopes.Count == 24 || outer.Name.Span.Length > limit) return false;
            scopes.Push(outer.Name);
        }

        string[] labels = scopes.Select(name => string.Concat(name.DescendantTokens().Select(token => token.Text))).ToArray();
        string[] values = scopes.Select(name => string.Concat(name.DescendantTokens().Select(token => token.ValueText))).ToArray();
        string label = string.Join('.', labels);
        string value = string.Join('.', values);
        if (label.Length == 0 || value.Length == 0 || label.Length > limit || value.Length > limit) return false;
        names = (value, label);
        return true;
    }

    private static bool TryReadPrimaryOwner(
        TypeDeclarationSyntax type, int limit, out (string Name, string Label) names)
    {
        names = default;
        var parts = new Stack<(string Name, string Label)>();
        SyntaxNode? scope = type;
        for (; scope is TypeDeclarationSyntax owner; scope = scope.Parent)
        {
            int arity = owner.TypeParameterList?.Parameters.Count ?? 0;
            if (parts.Count == 24 || owner.Identifier.IsMissing || owner.Identifier.Span.Length > limit
                || arity >= limit) return false;
            string suffix = arity == 0 ? "" : "<" + new string(',', arity - 1) + ">";
            parts.Push((owner.Identifier.ValueText + suffix, owner.Identifier.Text + suffix));
        }
        if (scope is BaseNamespaceDeclarationSyntax ns)
        {
            if (!TryReadNamespaceNames(ns, limit, out var qualifiedNamespace)) return false;
            parts.Push(qualifiedNamespace);
        }
        string name = string.Join('.', parts.Select(part => part.Name));
        string label = string.Join('.', parts.Select(part => part.Label));
        if (name.Length == 0 || label.Length == 0 || name.Length > limit || label.Length > limit) return false;
        names = (name, label);
        return true;
    }

    private static string? DeclaredOwnerPrefix(MethodDeclarationSyntax method, bool useTokenText)
    {
        if (method.Identifier.IsMissing) return null;
        // File-local syntax qualification only. Do not infer a resolved overload.
        var parts = new Stack<string>();
        parts.Push(Text(method.Identifier));
        foreach (SyntaxNode outer in method.Ancestors())
        {
            if (outer is TypeDeclarationSyntax type && !type.Identifier.IsMissing)
                parts.Push(Text(type.Identifier));
            else if (outer is BaseNamespaceDeclarationSyntax scope)
                parts.Push(string.Concat(scope.Name.DescendantTokens().Select(Text)));
            if (parts.Count > 24) return null;
        }
        string qualified = string.Join('.', parts);
        return qualified.Length is > 0 and < MaxSignatureCharacters ? qualified : null;

        string Text(SyntaxToken token) => useTokenText ? token.Text : token.ValueText;
    }

    private static string Signature(SyntaxNode declaration, int end, bool redactMemberDetails) =>
        string.Join(' ', declaration.DescendantTokens(
                descendIntoChildren: node => !redactMemberDetails || node is not (AttributeListSyntax or EqualsValueClauseSyntax),
                descendIntoTrivia: false)
            .TakeWhile(token => token.SpanStart < end)
            .Take(120)
            .Select(token => token.Text));
}
