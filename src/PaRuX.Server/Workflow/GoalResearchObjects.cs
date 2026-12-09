using System.Security.Cryptography;
using System.Text.RegularExpressions;
using PaRuX.Contracts;

namespace PaRuX.Server.Workflow;

internal sealed record GoalResearchPrintablePair(int IdeaIndex, string StlFile, int StlBytes, string StlSha256,
    int PngBytes, string PngSha256, GoalResearchDesignObservation? Design);

/// <summary>When the private goal is about 3D printing, each drafted idea also gets a printable STL and a preview.</summary>
internal static class GoalResearchObjects
{
    internal static readonly TimeSpan Budget = TimeSpan.FromMinutes(40);

    private const int MaxPairFileBytes = 32 * 1024 * 1024;
    private const int MaxPairBase64Characters = 4 * ((MaxPairFileBytes + 2) / 3);
    private const RegexOptions IntentMatching = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex StlIntent = new(@"\bstl\b", IntentMatching);
    private const string PrintTerm = @"(?:print(?:ed|ing|able|er|ers)?|stamp(?:a|are|ato|ata|ati|ate|abile|abili|ante|anti))";
    private static readonly Regex ThreeDimensionalPrinting = new(
        @"\b(?:3[\s-]?d[\s-]+(?:(?:models?|objects?)\s+for\s+)?" + PrintTerm
        + "|" + PrintTerm + @"[\s-]+(?:in\s+)?3[\s-]?d)\b", IntentMatching);
    private static readonly Regex NoFiles = new(
        @"\b(?:without\s+(?:(?:generating|creating|making)\s+)?(?:(?:any|an?)\s+)?(?:files|stls?|artifacts)|"
        + @"do\s+not\s+(?:generate|create|make)\s+(?:(?:any|an?)\s+)?(?:files|stls?|artifacts)|"
        + @"(?:no\s+(?:stls?|files)|text[\s-]+only)|"
        + @"senza\s+(?:(?:generare|creare)\s+)?(?:(?:un|uno)\s+)?(?:file|stl|allegati)|"
        + @"non\s+(?:generare|creare)\s+(?:file|stl|allegati)|solo\s+testo)\b", IntentMatching);
    // Each run tags its files, so a run stopped half way never puts a new file under an older draft's idea.
    // Untagged names come from drafts saved before tagging.
    private static readonly Regex FileRx = new(@"^idea-\d{1,2}(?:-[0-9a-f]{8})?\.stl\z", RegexOptions.CultureInvariant);

    internal static bool Wanted(string goal) =>
        !NoFiles.IsMatch(goal) && (StlIntent.IsMatch(goal) || ThreeDimensionalPrinting.IsMatch(goal));

    internal static bool IsFileName(string name) => FileRx.IsMatch(name);

    internal static bool ValidObservation(GoalResearchDesignObservation observation) => observation.Kind switch
    {
        "reference_template" => observation.ModelFile is null && observation.Route is null && !observation.UsedStandardFallback,
        "local_model" => observation.ModelFile is { Length: > 5 and <= 255 } file
            && file.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
            && !file.Any(c => c is '/' or '\\' or ':' || char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)
            && observation.Route is { } route
            && GoalResearchLocalStage.ValidStageRoute(route, GoalResearchStage.DesignObject)
            && (!observation.UsedStandardFallback || route.ResolvedRole == "standard"),
        _ => false
    };

    internal sealed class PreparedDraft(GoalResearchDraft draft, string folder, IReadOnlyList<string> owned)
    {
        private IReadOnlyList<string>? _owned = owned;
        internal GoalResearchDraft Draft { get; } = draft;

        internal void DiscardUnpublishedFiles()
        {
            if (Interlocked.Exchange(ref _owned, null) is { } files) DiscardPairs(folder, files);
        }
    }

    internal static async Task<PreparedDraft> PrepareAsync(GoalResearchDraft draft, string folder,
        Func<string, CancellationToken, Task<PrintableModelResponse>> design, Action checkAdmission, TimeSpan budget,
        CancellationToken ct, IReadOnlyList<GoalResearchPrintablePair>? recovered = null,
        Func<GoalResearchPrintablePair, bool>? checkpoint = null)
    {
        var ideas = draft.Ideas.ToArray();
        string tag = Guid.NewGuid().ToString("N")[..8];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(budget);
        var created = new List<string>(ideas.Length);
        var confirmed = new GoalResearchPrintablePair?[ideas.Length];
        bool returningDraft = false;
        try
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!TryPrepareOutputFolder(folder))
                    return new PreparedDraft(draft, folder, []);
                // Restore every proven pair first. A failed or slow early idea must not hide
                // later pairs completed before this run was parked.
                if (recovered is not null)
                    foreach (var pair in recovered)
                    {
                        checkAdmission();
                        if (ValidPair(pair, ideas.Length) && PairMatches(folder, pair, limit.Token))
                            confirmed[pair.IdeaIndex] = pair;
                    }
                for (int index = 0; index < ideas.Length; index++)
                {
                    checkAdmission();
                    if (confirmed[index] is not null) continue;
                    PrintableModelResponse model = await design(ideas[index].Idea, limit.Token).ConfigureAwait(false);
                    limit.Token.ThrowIfCancellationRequested();
                    // A timed-out design leaves the idea in the draft; only the distinct
                    // small-model result stops further attempts for this run.
                    if (model.ErrorCode == "needs_larger_model") break;
                    if (!string.IsNullOrEmpty(model.ErrorCode)
                        || model.StlBase64 is not { Length: > 0 and <= MaxPairBase64Characters } stlText
                        || model.PreviewPngBase64 is not { Length: > 0 and <= MaxPairBase64Characters } previewText)
                        continue;

                    byte[] stl, preview;
                    try
                    {
                        stl = Convert.FromBase64String(stlText);
                        preview = Convert.FromBase64String(previewText);
                    }
                    catch (FormatException) { continue; }
                    if (stl.Length is 0 or > MaxPairFileBytes || preview.Length is 0 or > MaxPairFileBytes) continue;
                    string name = $"idea-{index + 1}-{tag}.stl";
                    await WritePairAsync(folder, name, stl, preview, limit.Token).ConfigureAwait(false);
                    var observation = model.DesignObservation is { } observed && observed.Kind == model.GenerationKind
                        && ValidObservation(observed) && (observed.Kind != "local_model" || observed.ModelFile == model.ModelFile)
                            ? observed : null;
                    var pair = new GoalResearchPrintablePair(index, name, stl.Length, Digest(stl), preview.Length, Digest(preview),
                        observation);
                    if (checkpoint is null)
                    {
                        created.Add(name);
                    }
                    else
                    {
                        try
                        {
                            if (!checkpoint(pair))
                                throw new OperationCanceledException("The active printable draft no longer owns the result.");
                        }
                        catch (OperationCanceledException)
                        {
                            // A rejected state write did not transfer ownership to the private checkpoint.
                            DiscardVerifiedPairs(folder, [pair]);
                            throw;
                        }
                        // Only the durable schedule now owns these bytes. Cancellation may park it.
                    }
                    confirmed[index] = pair;
                }
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

            // Only complete verified pairs reach the final receipt, including those from a previous lease.
            // Stop never returns this draft; the schedule decides whether to park or settle its checkpoints.
            ct.ThrowIfCancellationRequested();
            foreach (var pair in confirmed)
            {
                if (pair is null || !PairMatches(folder, pair, ct)) continue;
                ideas[pair.IdeaIndex] = ideas[pair.IdeaIndex] with { StlFile = pair.StlFile, Design = pair.Design };
            }
            var prepared = new PreparedDraft(draft with { Ideas = ideas }, folder, created);
            returningDraft = true;
            return prepared;
        }
        finally
        {
            if (!returningDraft) DiscardPairs(folder, created);
        }
    }

    internal static bool ValidPair(GoalResearchPrintablePair pair, int ideaCount) =>
        pair.IdeaIndex >= 0 && pair.IdeaIndex < ideaCount
        && pair.StlFile is { } name && IsFileName(name)
        && name.StartsWith($"idea-{pair.IdeaIndex + 1}-", StringComparison.Ordinal)
        && pair.StlBytes is > 0 and <= MaxPairFileBytes && pair.PngBytes is > 0 and <= MaxPairFileBytes
        && GoalResearchApprovalStore.IsRevision(pair.StlSha256) && GoalResearchApprovalStore.IsRevision(pair.PngSha256)
        && (pair.Design is null || ValidObservation(pair.Design));

    internal static bool PairMatches(string folder, GoalResearchPrintablePair pair, CancellationToken ct = default)
    {
        if (!ValidPair(pair, 10)) return false;
        return FileMatches(folder, pair.StlFile, pair.StlBytes, pair.StlSha256, ct)
            && FileMatches(folder, Path.ChangeExtension(pair.StlFile, ".png"), pair.PngBytes, pair.PngSha256, ct);
    }

    internal static void DiscardVerifiedPairs(string folder, IEnumerable<GoalResearchPrintablePair> pairs)
    {
        foreach (var pair in pairs)
        {
            // If either member was replaced or is unprovable, never delete either member.
            if (!PairMatches(folder, pair)) continue;
            if (FileMatches(folder, pair.StlFile, pair.StlBytes, pair.StlSha256, default))
                DeleteOwned(Path.Combine(folder, pair.StlFile));
            string preview = Path.ChangeExtension(pair.StlFile, ".png");
            if (FileMatches(folder, preview, pair.PngBytes, pair.PngSha256, default))
                DeleteOwned(Path.Combine(folder, preview));
        }
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static bool FileMatches(string folder, string name, int length, string digest, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (!HasOrdinaryOutputFolder(folder)) return false;
            string path = Path.Combine(folder, name);
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                return false;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length != length) return false;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> buffer = stackalloc byte[8192];
            for (int left = length; left > 0;)
            {
                ct.ThrowIfCancellationRequested();
                int read = file.Read(buffer[..Math.Min(left, buffer.Length)]);
                if (read == 0) return false;
                sha.AppendData(buffer[..read]);
                left -= read;
            }
            return file.ReadByte() == -1 && Convert.ToHexStringLower(sha.GetHashAndReset()) == digest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private const string InvalidOutputFolderMessage =
        "The scheduled printable output folder or one of its parents is not an ordinary directory.";

    private static InvalidOperationException InvalidOutputFolder() => new(InvalidOutputFolderMessage);

    internal static bool TryPrepareOutputFolder(string folder)
    {
        if (!Path.IsPathFullyQualified(folder)) return false;
        try
        {
            if (!GoalResearchApprovalStore.CheckDirectory(folder, InvalidOutputFolder))
                Directory.CreateDirectory(folder);
            return GoalResearchApprovalStore.CheckDirectory(folder, InvalidOutputFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool HasOrdinaryOutputFolder(string folder)
    {
        try { return GoalResearchApprovalStore.CheckDirectory(folder, InvalidOutputFolder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { return false; }
    }

    private static void DiscardPairs(string folder, IReadOnlyList<string> owned)
    {
        foreach (string file in owned)
        {
            if (!HasOrdinaryOutputFolder(folder)) return;
            DeleteOwned(Path.Combine(folder, file));
            if (!HasOrdinaryOutputFolder(folder)) return;
            DeleteOwned(Path.Combine(folder, Path.ChangeExtension(file, ".png")));
        }
    }

    internal static async Task WritePairAsync(string folder, string name, byte[] stl, byte[] preview, CancellationToken ct)
    {
        if (!IsFileName(name)) throw new InvalidDataException("A plain generated STL file name is required.");
        ct.ThrowIfCancellationRequested();
        if (!HasOrdinaryOutputFolder(folder)) throw new IOException(InvalidOutputFolderMessage);
        string stlPath = Path.Combine(folder, name);
        string previewPath = Path.Combine(folder, Path.ChangeExtension(name, ".png"));
        bool ownsStl = false, ownsPreview = false, bothWritten = false;
        try
        {
            await using (var file = new FileStream(stlPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsStl = true;
                await file.WriteAsync(stl, ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            if (!HasOrdinaryOutputFolder(folder)) throw new IOException(InvalidOutputFolderMessage);
            await using (var file = new FileStream(previewPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsPreview = true;
                await file.WriteAsync(preview, ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            if (!HasOrdinaryOutputFolder(folder)) throw new IOException(InvalidOutputFolderMessage);
            bothWritten = true;
        }
        finally
        {
            if (!bothWritten)
            {
                if (ownsStl && HasOrdinaryOutputFolder(folder)) DeleteOwned(stlPath);
                if (ownsPreview && HasOrdinaryOutputFolder(folder)) DeleteOwned(previewPath);
            }
        }
    }

    private static void DeleteOwned(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Only the previous receipt returned by the successful commit authorizes cleanup.
    /// The folder may also contain unrelated files or a pair from an uncertain write; never enumerate it.</summary>
    internal static void PruneSuperseded(string folder, GoalResearchDraft replaced, GoalResearchDraft saved)
    {
        var keep = saved.Ideas.Select(idea => idea.StlFile).OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var superseded = replaced.Ideas.Select(idea => idea.StlFile).OfType<string>()
            .Where(file => IsFileName(file) && !keep.Contains(file)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        DiscardPairs(folder, superseded);
    }
}
