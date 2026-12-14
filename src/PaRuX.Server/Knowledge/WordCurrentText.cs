using System.Text;
using DocumentFormat.OpenXml;

namespace PaRuX.Server.Knowledge;

/// <summary>Read the current Word projection, not the contents of removed or moved-away revisions.</summary>
internal static class WordCurrentText
{
    internal static string Read(OpenXmlElement root, CancellationToken ct)
    {
        var text = new StringBuilder();
        foreach (OpenXmlElement node in CurrentSubtree(root, ct))
            if (!node.HasChildren) text.Append(node.InnerText);
        return text.ToString();
    }

    internal static IEnumerable<OpenXmlElement> CurrentSubtree(OpenXmlElement root, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Removed(root)) yield break;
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
                if (Removed(node)) continue;
                yield return node;
                if (node.HasChildren) branches.Push(node.ChildElements.GetEnumerator());
            }
        }
        finally
        {
            while (branches.TryPop(out var branch)) branch.Dispose();
        }
    }

    private static bool Removed(OpenXmlElement node) =>
        (node.NamespaceUri is "http://schemas.openxmlformats.org/wordprocessingml/2006/main"
            or "http://purl.oclc.org/ooxml/wordprocessingml/main")
        && (node.LocalName is "del" or "delText" or "delInstrText" or "moveFrom");
}
