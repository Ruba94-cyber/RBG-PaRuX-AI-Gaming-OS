namespace PaRuX.Server.ContextGraph;

/// <summary>Ephemeral intersection of an exact-file direct import and target declaration.
/// Neither proof is serialized into graph metadata, backups, topology rows or receipts.</summary>
internal static class JvmDirectImportEvidence
{
    internal const int MaximumWitnessBytes = 240_000;
    internal const int MaximumSourceCharacters = 2_500;
    internal const int MaximumLeafCandidates = 128;

    internal sealed record Source(IReadOnlySet<string> DirectImports, IReadOnlySet<string> UnconfirmedImports, bool Invalid = false);
    internal sealed record Observation(string? QualifiedTarget, Source Imports);
    internal static readonly Source Unconfirmed = new(new HashSet<string>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal), Invalid: true);
    internal static readonly Observation UnconfirmedFile = new(null, Unconfirmed);

    internal static Source PrepareSource(HashSet<string> direct, HashSet<string> refused)
    {
        int length = 2;
        foreach (string name in direct.Concat(refused))
        {
            length += name.Length + 3;
            if (length > MaximumSourceCharacters) return Unconfirmed;
        }
        return new(direct, refused);
    }

    internal static bool IsQualifiedName(string name)
    {
        if (name.Length is < 3 or > 120 || !name.Contains('.')) return false;
        bool first = true;
        foreach (char ch in name)
        {
            if (ch == '.')
            {
                if (first) return false;
                first = true;
            }
            else if (char.IsAsciiLetter(ch) || ch == '_' || (!first && char.IsAsciiDigit(ch))) first = false;
            else return false;
        }
        return !first;
    }

    internal sealed class TargetLookup
    {
        private readonly Dictionary<(bool Kotlin, string Leaf), List<(string Path, string Id)>> _byLeaf = new();
        private readonly IReadOnlySet<(string Extension, string Leaf)>? _limited;
        private readonly Func<string, Observation> _observe;

        internal TargetLookup(IEnumerable<(string Path, string Id)> files, Func<string, Observation> observe,
            CancellationToken ct, IReadOnlySet<(string Extension, string Leaf)>? limited = null)
        {
            _limited = limited;
            _observe = observe;
            foreach ((string path, string id) in files)
            {
                ct.ThrowIfCancellationRequested();
                string extension = Path.GetExtension(path).ToLowerInvariant();
                if (!JvmQualifiedDeclarationIndex.SupportsExtension(extension)) continue;
                var key = (extension == ".kt", Path.GetFileNameWithoutExtension(path));
                if (!_byLeaf.TryGetValue(key, out List<(string Path, string Id)>? rows))
                    _byLeaf.Add(key, rows = new());
                rows.Add((path, id));
            }
        }

        internal string? Find(string extension, string import)
        {
            int dot = import.LastIndexOf('.');
            if (dot <= 0) return null;
            string leaf = import[(dot + 1)..];
            if (_limited?.Contains((extension, leaf)) == true
                || !_byLeaf.TryGetValue((extension == ".kt", leaf), out List<(string Path, string Id)>? rows)
                || rows.Count > MaximumLeafCandidates) return null;

            string? found = null;
            int unknown = 0;
            foreach ((string path, string id) in rows)
            {
                Observation proof = _observe(id);
                if (ReferenceEquals(proof, UnconfirmedFile)) return null;
                if (proof.QualifiedTarget is null) { unknown++; continue; }
                if (!string.Equals(proof.QualifiedTarget, import, StringComparison.Ordinal)) continue;
                if (found is not null) return null;
                found = path;
            }
            if (unknown == 0) return found;
            // Keep the legacy result only if every examined target was genuinely
            // unknown, not if missing, contradicted or only partly examined.
            return unknown == 1 && rows.Count == 1 ? rows[0].Path : null;
        }
    }
}
