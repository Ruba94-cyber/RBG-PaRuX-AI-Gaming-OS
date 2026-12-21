namespace PaRuX.Contracts;

// ---- Dataset Hub: search Hugging Face for datasets, download a specific file with progress
// ---- and the same 700GB AI-storage-budget check ModelSearchResult/ModelDownloadRequest already
// ---- enforce for models (see AiStorageBudget in PaRuX.Server - the calculation is shared, not
// ---- duplicated). Downloads land under a PaRuX-managed directory, namespaced per repo (unlike
// ---- models, dataset files commonly share generic names like "train.jsonl" across repos). ----

public sealed class DatasetSearchResult
{
    public string RepoId { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public int Downloads { get; set; }
    public int Likes { get; set; }
    public List<DatasetFileOption> Files { get; set; } = new();
}

public sealed class DatasetFileOption
{
    public string FileName { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string DownloadUrl { get; set; } = string.Empty;
}

/// <summary>Phase 37 (License/Trust Manager) v1: real file listing plus whatever license Hugging
/// Face's per-repo metadata declares - null when the source has none recorded, never invented.</summary>
public sealed class DatasetRepoDetails
{
    public string? License { get; set; }
    public List<DatasetFileOption> Files { get; set; } = new();
}

public sealed class DatasetDownloadRequest
{
    public string RepoId { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string DownloadUrl { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
}

public sealed class DatasetDownloadStatus
{
    public string Id { get; set; } = string.Empty;
    public string RepoId { get; set; } = string.Empty;
    /// <summary>"queued" | "downloading" | "completed" | "failed" | "cancelled"</summary>
    public string Status { get; set; } = "queued";
    public string FileName { get; set; } = string.Empty;
    public long BytesDownloaded { get; set; }
    public long TotalBytes { get; set; }
    public string? Error { get; set; }
    public string? LocalPath { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }

    /// <summary>Same X-Linked-ETag/git-lfs-sha256 mechanism ModelDownloadStatus already uses -
    /// null when the source didn't expose a verifiable hash.</summary>
    public string? Sha256 { get; set; }

    /// <summary>"verified" | "failed" | "unavailable" - see ModelDownloadStatus.VerificationStatus
    /// for the identical semantics.</summary>
    public string? VerificationStatus { get; set; }
}

public sealed class DatasetInspectRequest
{
    public string SourcePath { get; set; } = string.Empty;
}

/// <summary>Result of inspecting/curating one already-downloaded dataset file. Supported input:
/// CSV, JSON array, JSON Lines and Parquet; see DatasetCurationService for bounded parsing.</summary>
public sealed class DatasetCurationReport
{
    public string SourcePath { get; set; } = string.Empty;
    /// <summary>"csv" | "json" | "jsonl" | "parquet" | "unsupported"</summary>
    public string DetectedFormat { get; set; } = string.Empty;
    public List<string> Columns { get; set; } = new();
    public int RowCount { get; set; }
    public int EmptyFieldCount { get; set; }
    public int DuplicateRowCount { get; set; }
    /// <summary>Fine-tuning readiness checks (chat template, length distribution, near-duplicates); null on a failed read.</summary>
    public DatasetQualityReport? Quality { get; set; }
    public string? Error { get; set; }
}

public sealed record TokenBucket(int UpToEstimatedTokens, int Rows);

/// <summary>Offline checks for fine-tuning preparation. Token figures are estimates (characters / 4), not a model tokenizer.</summary>
public sealed class DatasetQualityReport
{
    public int ConversationRows { get; set; }
    /// <summary>Issue kind (e.g. "repeated-role", "no-assistant-reply") to number of occurrences.</summary>
    public Dictionary<string, int> IssueCounts { get; set; } = new();
    public List<string> IssueSamples { get; set; } = new();
    public int EstimatedTokensP50 { get; set; }
    public int EstimatedTokensP95 { get; set; }
    public int EstimatedTokensMax { get; set; }
    public List<TokenBucket> EstimatedTokenBuckets { get; set; } = new();
    /// <summary>Rows above the largest bucket (8192 estimated tokens).</summary>
    public int OverflowRows { get; set; }
    public int NearDuplicateRows { get; set; }
    /// <summary>1-based row numbers of the first near-duplicates found.</summary>
    public List<int> NearDuplicateSamples { get; set; } = new();
}

public sealed class DatasetSplitRequest
{
    public string SourcePath { get; set; } = string.Empty;
    public double TrainFraction { get; set; } = 0.8;
    public double ValidationFraction { get; set; } = 0.1;
    /// <summary>The remainder (1 - Train - Validation) is the test split.</summary>
    public bool DeduplicateBeforeSplit { get; set; } = true;
    /// <summary>Deterministic shuffle seed so a re-run with the same input produces the same
    /// split - reproducibility matters for anything feeding Training Lab or Eval Lab.</summary>
    public int Seed { get; set; } = 42;
}

public sealed class DatasetSplitResult
{
    public string TrainPath { get; set; } = string.Empty;
    public string ValidationPath { get; set; } = string.Empty;
    public string TestPath { get; set; } = string.Empty;
    public int TrainCount { get; set; }
    public int ValidationCount { get; set; }
    public int TestCount { get; set; }
    public int DuplicatesRemoved { get; set; }
}

/// <summary>"Use for Eval" bridge. Column names are caller-supplied, never guessed: real datasets
/// use incompatible naming conventions and silently choosing a mapping would corrupt evaluation.</summary>
public sealed class ImportDatasetAsEvalCasesRequest
{
    public string SourcePath { get; set; } = string.Empty;
    public string TargetEvalDatasetId { get; set; } = string.Empty;
    public string PromptColumn { get; set; } = string.Empty;
    public string ExpectedBehaviorColumn { get; set; } = string.Empty;
    public string? SystemPromptColumn { get; set; }
}

public sealed class ImportDatasetAsEvalCasesResult
{
    public int CasesCreated { get; set; }
    /// <summary>Rows where required mapped cells were empty/whitespace.</summary>
    public int RowsSkipped { get; set; }
}


/// <summary>
/// Explicit, never inferred training recipe from an existing CSV/JSON/JSONL/Parquet dataset.
/// SFT uses prompt + answer; DPO uses prompt + chosen + rejected;
/// KTO uses prompt + completion + a literal true/false label.
/// </summary>
public sealed class TrainingDatasetRecipeRequest
{
    public string SourcePath { get; set; } = string.Empty;
    public string Method { get; set; } = TrainingMethod.Sft;
    public string PromptColumn { get; set; } = string.Empty;
    public string ResponseColumn { get; set; } = string.Empty;
    public string? ExtraColumn { get; set; }
    public string? SystemColumn { get; set; }
    /// <summary>True: run every check and return the first rows, but write nothing.</summary>
    public bool PreviewOnly { get; set; }
    /// <summary>Required for a save. Use the preview SHA-256 to bind the exact UTF-8 JSONL bytes.</summary>
    public string? ExpectedPreviewSha256 { get; set; }
}

public sealed class TrainingDatasetRecipeResult
{
    public string TrainJsonlPath { get; set; } = string.Empty;
    public string Method { get; set; } = TrainingMethod.Sft;
    public int SourceRows { get; set; }
    public int WrittenRows { get; set; }
    public int SkippedRows { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    /// <summary>SHA-256 of every prepared row, including those omitted from the visible sample.</summary>
    public string PreviewSha256 { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
    /// <summary>First rows (JSONL lines) of the result; filled for preview and for written recipes.</summary>
    public List<string> Preview { get; set; } = new();
}

public sealed class TrainingDocumentRecipeRequest
{
    public string SourcePath { get; set; } = string.Empty;
    /// <summary>Target characters per training row (500 - 8,000).</summary>
    public int ChunkCharacters { get; set; } = 2000;
    /// <summary>Characters repeated between neighbouring rows so a sentence is not cut off from its context.</summary>
    public int OverlapCharacters { get; set; } = 200;
    /// <summary>True (default): return the preview only and write nothing.</summary>
    public bool PreviewOnly { get; set; } = true;
    /// <summary>Required for a save. Use the preview SHA-256 to bind the exact prepared bytes.</summary>
    public string? ExpectedPreviewSha256 { get; set; }
}

public sealed class TrainingDocumentRecipePreview
{
    public string Method { get; set; } = TrainingMethod.ContinuedPretraining;
    public string SourceFormat { get; set; } = string.Empty;
    public int ExtractedCharacters { get; set; }
    public int Rows { get; set; }
    public bool Truncated { get; set; }
    /// <summary>First rows as they would be written (each at most 400 characters shown).</summary>
    public List<string> Preview { get; set; } = new();
    public string? TrainJsonlPath { get; set; }
    public string? Sha256 { get; set; }
    public string PreviewSha256 { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
}

/// <summary>Exact physical PDF pages, through a route that cannot be mistaken for a whole-document request.</summary>
public sealed class TrainingPdfPagesRecipeRequest
{
    internal const string Route = "/api/v1/datasets/document-recipe/pdf-pages";

    public string SourcePath { get; set; } = string.Empty;
    public int FirstPage { get; set; }
    public int LastPage { get; set; }
    public bool PreviewOnly { get; set; } = true;
    public string? ExpectedPreviewSha256 { get; set; }
    public string? ExpectedSelectionSha256 { get; set; }
}

public sealed class TrainingPdfPagesRecipePreview
{
    public int FirstPage { get; set; }
    public int LastPage { get; set; }
    public int DocumentPageCount { get; set; }
    /// <summary>Selection and preview equality witness. Not a signature or authentication token.</summary>
    public string SelectionSha256 { get; set; } = string.Empty;
    public TrainingDocumentRecipePreview? Recipe { get; set; }
}

/// <summary>Explicit whole-group split settings. This does not change the legacy ungrouped split.</summary>
public sealed class GroupedDatasetSplitRequest
{
    public string SourcePath { get; set; } = string.Empty;
    public string GroupColumn { get; set; } = string.Empty;
    public int TrainBasisPoints { get; set; } = 8000;
    public int ValidationBasisPoints { get; set; } = 1000;
    public int Seed { get; set; } = 42;
}

/// <summary>Read-only group split evidence. It does not return row content, group values or file paths.</summary>
public sealed class GroupedDatasetSplitPreview
{
    public string Algorithm { get; init; } = string.Empty;
    public string SourceSha256 { get; init; } = string.Empty;
    public string PreviewSha256 { get; init; } = string.Empty;
    public int SourceRows { get; init; }
    public int TotalGroups { get; init; }
    public GroupedDatasetSplitPartition Train { get; init; } = new();
    public GroupedDatasetSplitPartition Validation { get; init; } = new();
    public GroupedDatasetSplitPartition Test { get; init; } = new();
}

public sealed class GroupedDatasetSplitPartition
{
    public int Rows { get; init; }
    public int Groups { get; init; }
    public long Bytes { get; init; }
    public string Sha256 { get; init; } = string.Empty;
}
