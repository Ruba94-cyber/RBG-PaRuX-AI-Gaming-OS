using System.Text.RegularExpressions;
using PaRuX.Contracts;

namespace PaRuX.Server.Workflow;

/// <summary>When the private goal is about 3D printing, each drafted idea also gets a printable STL and a preview.</summary>
internal static class GoalResearchObjects
{
    internal static readonly TimeSpan Budget = TimeSpan.FromMinutes(40);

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
        CancellationToken ct)
    {
        var ideas = draft.Ideas.ToArray();
        string tag = Guid.NewGuid().ToString("N")[..8];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(budget);
        var created = new List<string>(ideas.Length);
        bool returningDraft = false;
        try
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!TryPrepareOutputFolder(folder))
                    return new PreparedDraft(draft, folder, []);
                for (int index = 0; index < ideas.Length; index++)
                {
                    checkAdmission();
                    PrintableModelResponse model = await design(ideas[index].Idea, limit.Token).ConfigureAwait(false);
                    limit.Token.ThrowIfCancellationRequested();
                    // A timed-out design leaves the idea in the draft; only the distinct
                    // small-model result stops further attempts for this run.
                    if (model.ErrorCode == "needs_larger_model") break;
                    if (!string.IsNullOrEmpty(model.ErrorCode)
                        || string.IsNullOrWhiteSpace(model.StlBase64) || string.IsNullOrWhiteSpace(model.PreviewPngBase64))
                        continue;

                    byte[] stl, preview;
                    try
                    {
                        stl = Convert.FromBase64String(model.StlBase64);
                        preview = Convert.FromBase64String(model.PreviewPngBase64);
                    }
                    catch (FormatException) { continue; }
                    if (stl.Length == 0 || preview.Length == 0) continue;
                    string name = $"idea-{index + 1}-{tag}.stl";
                    await WritePairAsync(folder, name, stl, preview, limit.Token).ConfigureAwait(false);
                    created.Add(name);
                    ideas[index] = ideas[index] with
                    {
                        StlFile = name,
                        Design = model.DesignObservation is { } observed && observed.Kind == model.GenerationKind
                            && ValidObservation(observed) && (observed.Kind != "local_model" || observed.ModelFile == model.ModelFile)
                                ? observed : null
                    };
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

            // The local design budget can return complete earlier pairs. A real Stop/revocation
            // returns no draft and must not leave new pairs or touch any previously saved ones.
            ct.ThrowIfCancellationRequested();
            var prepared = new PreparedDraft(draft with { Ideas = ideas }, folder, created);
            returningDraft = true;
            return prepared;
        }
        finally
        {
            if (!returningDraft) DiscardPairs(folder, created);
        }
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
