using System.Text.RegularExpressions;
using PaRuX.Contracts;

namespace PaRuX.Server.Workflow;

/// <summary>When the private goal is about 3D printing, each drafted idea also gets a printable STL and a preview.</summary>
internal static class GoalResearchObjects
{
    internal static readonly TimeSpan Budget = TimeSpan.FromMinutes(40);

    private static readonly Regex WantedRx = new(@"\b(?:stl|3[\s-]?d)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FileRx = new(@"^idea-\d{1,2}\.stl$", RegexOptions.CultureInvariant);

    internal static bool Wanted(string goal) => WantedRx.IsMatch(goal);

    internal static bool IsFileName(string name) => FileRx.IsMatch(name);

    internal static async Task<GoalResearchDraft> AddAsync(GoalResearchDraft draft, string folder,
        Func<string, CancellationToken, Task<PrintableModelResponse>> design, Action checkAdmission, TimeSpan budget,
        CancellationToken ct)
    {
        var ideas = draft.Ideas.ToArray();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(budget);
        try
        {
            // Only the latest draft is kept, so its files replace the earlier ones.
            Directory.CreateDirectory(folder);
            foreach (string old in Directory.EnumerateFiles(folder, "idea-*")) File.Delete(old);
            for (int index = 0; index < ideas.Length; index++)
            {
                checkAdmission();
                PrintableModelResponse model = await design(ideas[index].Idea, limit.Token).ConfigureAwait(false);
                if (model.ErrorCode is "needs_larger_model" or "model_unavailable") break;
                if (!string.IsNullOrEmpty(model.ErrorCode)) continue;
                string name = $"idea-{index + 1}.stl";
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
}
