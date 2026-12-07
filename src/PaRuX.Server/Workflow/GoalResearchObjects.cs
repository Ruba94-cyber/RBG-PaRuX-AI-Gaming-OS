using System.Text.RegularExpressions;
using PaRuX.Contracts;

namespace PaRuX.Server.Workflow;

/// <summary>When the private goal is about 3D printing, each drafted idea also gets a printable STL and a preview.</summary>
internal static class GoalResearchObjects
{
    internal static readonly TimeSpan Budget = TimeSpan.FromMinutes(40);

    private static readonly Regex WantedRx = new(@"\b(?:stl|3[\s-]?d)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // Each run tags its files, so a run stopped half way never puts a new file under an older draft's idea.
    // Untagged names come from drafts saved before tagging.
    private static readonly Regex FileRx = new(@"^idea-\d{1,2}(?:-[0-9a-f]{8})?\.stl\z", RegexOptions.CultureInvariant);

    internal static bool Wanted(string goal) => WantedRx.IsMatch(goal);

    internal static bool IsFileName(string name) => FileRx.IsMatch(name);

    internal static async Task<GoalResearchDraft> AddAsync(GoalResearchDraft draft, string folder,
        Func<string, CancellationToken, Task<PrintableModelResponse>> design, Action checkAdmission, TimeSpan budget,
        CancellationToken ct)
    {
        var ideas = draft.Ideas.ToArray();
        string tag = Guid.NewGuid().ToString("N")[..8];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(budget);
        try
        {
            Directory.CreateDirectory(folder);
            for (int index = 0; index < ideas.Length; index++)
            {
                checkAdmission();
                PrintableModelResponse model = await design(ideas[index].Idea, limit.Token).ConfigureAwait(false);
                // A design that ran out of time looks like an unavailable model; the next idea still gets its chance and the
                // overall budget ends the loop. Only a model too small for design stops it at once.
                if (model.ErrorCode == "needs_larger_model") break;
                if (!string.IsNullOrEmpty(model.ErrorCode)) continue;
                string name = $"idea-{index + 1}-{tag}.stl";
                await File.WriteAllBytesAsync(Path.Combine(folder, name), Convert.FromBase64String(model.StlBase64), limit.Token)
                    .ConfigureAwait(false);
                await File.WriteAllBytesAsync(Path.Combine(folder, Path.ChangeExtension(name, ".png")),
                    Convert.FromBase64String(model.PreviewPngBase64), limit.Token).ConfigureAwait(false);
                ideas[index] = ideas[index] with { StlFile = name };
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return draft with { Ideas = ideas };
    }

    /// <summary>After the draft is saved, removes the files no saved idea points to.</summary>
    internal static void Prune(string folder, GoalResearchDraft saved)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            var keep = saved.Ideas.Select(idea => idea.StlFile).OfType<string>()
                .SelectMany(file => new[] { file, Path.ChangeExtension(file, ".png") }).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.EnumerateFiles(folder, "idea-*"))
                if (!keep.Contains(Path.GetFileName(file))) File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
