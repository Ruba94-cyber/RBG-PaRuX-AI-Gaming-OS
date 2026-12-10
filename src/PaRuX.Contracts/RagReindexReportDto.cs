namespace PaRuX.Contracts;

/// <summary>Indexed totals and an optional count of input files deferred by this reindex run.</summary>
public sealed class RagReindexReportDto
{
    public int DocumentCount { get; set; }
    public int ChunkCount { get; set; }
    public bool BackgroundIndexing { get; set; }
    /// <summary>Null when an older Core or the Corporate background route does not report this count.</summary>
    public int? DeferredDocumentCount { get; set; }
}
