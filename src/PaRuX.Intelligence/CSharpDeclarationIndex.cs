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

    public static List<(string Name, string Signature, int LineNumber)>? TryRead(string[] lines)
    {
        long size = 0;
        foreach (string line in lines)
        {
            size += line.Length + 1L;
            if (size > MaxCharacters) return null;
        }
        var tree = CSharpSyntaxTree.ParseText(string.Join('\n', lines),
            new CSharpParseOptions(LanguageVersion.Latest));
        var root = tree.GetRoot();
        if (root.ContainsDiagnostics && tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
            return null;

        var result = new List<(string, string, int)>();
        foreach (SyntaxNode declaration in root.DescendantNodes(
            descendIntoChildren: node => node is not (BaseMethodDeclarationSyntax or
                PropertyDeclarationSyntax or FieldDeclarationSyntax)))
        {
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
                _ => default
            };
            if (identifier.RawKind == 0 || identifier.IsMissing || end <= declaration.SpanStart) continue;
            // Do not surface comments, disabled blocks, bodies or string-trivia as signature text.
            string signature = string.Join(' ', declaration.DescendantTokens(descendIntoTrivia: false)
                .TakeWhile(token => token.SpanStart < end)
                .Take(120)
                .Select(token => token.Text));
            if (signature.Length > MaxSignatureCharacters)
                signature = signature[..MaxSignatureCharacters] + "…";
            int line = tree.GetLineSpan(identifier.Span).StartLinePosition.Line + 1;
            result.Add((identifier.ValueText, signature, line));
            if (result.Count == MaxDeclarations) break;
        }
        return result;
    }
}
