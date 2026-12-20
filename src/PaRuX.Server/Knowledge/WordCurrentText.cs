using System.Text;
using DocumentFormat.OpenXml;

namespace PaRuX.Server.Knowledge;

/// <summary>Read the current Word projection, without removed revisions or directly hidden text runs.</summary>
internal static class WordCurrentText
{
    internal static string Read(OpenXmlElement root, CancellationToken ct)
    {
        var text = new StringBuilder();
        foreach (OpenXmlElement node in CurrentSubtree(root, ct))
            if (!node.HasChildren) text.Append(node.InnerText);
        return text.ToString();
    }

    // Word paragraphs and cells keep the existing current-text projection
    // and Trim semantics, but never concatenate beyond their remaining budget.
    // A long trailing whitespace run alone does not make a short block partial.
    internal static bool TryReadTrimmed(OpenXmlElement root, int limit, CancellationToken ct, out string value)
    {
        value = string.Empty;
        var text = new StringBuilder();
        int meaningfulLength = 0;
        bool pendingWhitespaceExceedsLimit = false;
        foreach (OpenXmlElement node in CurrentSubtree(root, ct))
        {
            if (node.HasChildren) continue;
            ReadOnlySpan<char> leaf = node.InnerText.AsSpan();
            if (meaningfulLength == 0) leaf = leaf.TrimStart();
            int body = leaf.TrimEnd().Length;
            if (body != 0)
            {
                if (pendingWhitespaceExceedsLimit || body > limit - text.Length) return false;
                text.Append(leaf[..body]);
                meaningfulLength = text.Length;
            }
            ReadOnlySpan<char> trailing = leaf[body..];
            int available = limit - text.Length;
            int keep = Math.Min(available, trailing.Length);
            if (keep > 0) text.Append(trailing[..keep]);
            pendingWhitespaceExceedsLimit |= keep < trailing.Length;
        }
        value = text.ToString(0, meaningfulLength);
        return true;
    }

    internal static IEnumerable<OpenXmlElement> CurrentSubtree(OpenXmlElement root, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Excluded(root)) yield break;
        yield return root;
        if (!root.HasChildren) yield break;

        // Prune exact revision subtrees without recursion or enumerating their
        // text. Keep the existing document order for current and inserted runs.
        var branches = new Stack<IEnumerator<OpenXmlElement>>();
        branches.Push(root.ChildElements.GetEnumerator());
        try
        {
            while (branches.Count != 0)
            {
                ct.ThrowIfCancellationRequested();
                IEnumerator<OpenXmlElement> children = branches.Peek();
                if (!children.MoveNext())
                {
                    branches.Pop().Dispose();
                    continue;
                }
                OpenXmlElement node = children.Current;
                if (Excluded(node)) continue;
                yield return node;
                if (node.HasChildren) branches.Push(node.ChildElements.GetEnumerator());
            }
        }
        finally
        {
            while (branches.TryPop(out var branch)) branch.Dispose();
        }
    }

    private static bool Excluded(OpenXmlElement node) =>
        // The extractor does not negotiate Word compatibility features. Do
        // not combine a Choice and its fallback as if both were visible text.
        (node.LocalName == "AlternateContent"
            && node.NamespaceUri == "http://schemas.openxmlformats.org/markup-compatibility/2006")
        || (IsWordNamespace(node.NamespaceUri)
            && (node.LocalName is "del" or "delText" or "delInstrText" or "moveFrom"
                || (node.LocalName == "r" && HasDirectHiddenText(node))));

    private static bool HasDirectHiddenText(OpenXmlElement run)
    {
        // Only direct run formatting authorizes omission. Historical rPrChange
        // entries, web-only flags and style inheritance are not expanded here.
        foreach (OpenXmlElement properties in run.ChildElements)
        {
            if (properties.LocalName != "rPr" || !IsWordNamespace(properties.NamespaceUri)) continue;
            foreach (OpenXmlElement flag in properties.ChildElements)
            {
                if (flag.LocalName != "vanish" || !IsWordNamespace(flag.NamespaceUri)) continue;
                var values = flag.GetAttributes()
                    .Where(attribute => attribute.LocalName == "val" && IsWordNamespace(attribute.NamespaceUri))
                    .Take(2).ToArray();
                // Absence means on; malformed/multiple declarations are not
                // proof of visibility. A single explicit false remains visible.
                if (values.Length != 1 || values[0].Value?.Trim() is not ("0" or "false" or "off"))
                    return true;
            }
        }
        return false;
    }

    private static bool IsWordNamespace(string? namespaceUri) => namespaceUri is
        "http://schemas.openxmlformats.org/wordprocessingml/2006/main"
        or "http://purl.oclc.org/ooxml/wordprocessingml/main";
}
