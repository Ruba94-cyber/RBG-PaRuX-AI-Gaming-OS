using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

internal static class ChatPrintableRevisionPolicy
{
    private static readonly Regex UnplacedHole = new(
        @"^(?:add (?:a )?(?<mm>[0-9]{1,2}(?:[.,][0-9])?)\s*mm (?:through[- ])?hole|(?<it>(?:aggiungi (?:un )?)?foro(?: passante)? da) (?<mm>[0-9]{1,2}(?:[.,][0-9])?)\s*mm)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex AnswerOffset = new(
        @"^(?:(?:at|a) )?(?<offset>x=[+-]?[0-9]{1,2}(?:[.,][0-9])? y=[+-]?[0-9]{1,2}(?:[.,][0-9])? mm)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // An immediate clarification or an explicit local clearance refusal may bind
    // a position to its original target. Never guess from earlier conversation text.
    internal static (ChatMessage? Target, bool NeedsPosition, string? ResolvedInstruction) InspectFollowUp(
        Conversation owner, string? text)
    {
        if (text is null || text.Length > PrintableHoleRevision.MaximumCombinedBoreInstructionLength
            || (text.Length > 80 && !PrintableHoleRevision.IsLatestBoreMoveResizeIntent(text))) return default;
        if (owner.IsIncognito && (PrintableHoleRevision.IsLatestBoreMoveResizeIntent(text)
            || PrintableReferencePhrasing.IsStandRefitIntent(text))) return default;
        string answer = Normalize(text);
        ChatMessage? last = owner.Messages.LastOrDefault();
        if (last is { Role: "assistant", IsStreaming: false, IsError: true, TextInterruption: null,
                PrintableHoleRetry: { } retry, Attachments.Count: 0 }
            && owner.Messages.Count >= 3)
        {
            ChatMessage request = owner.Messages[^2];
            ChatMessage? target = EligibleBoreTarget(owner, request);
            if (target is not null && MatchesBoreRetry(owner, request, target, retry)
                && PrintableHoleRevision.TryParse(request.Content, out PrintableHolePlacement prior))
            {
                string diameter = FormattableString.Invariant($"{prior.DiameterMm:0.#}");
                string? resolved = ResolvePlacementAnswer(diameter,
                    request.Content.TrimStart().StartsWith("aggiungi ", StringComparison.OrdinalIgnoreCase), answer);
                if (PrintableHoleRevision.TryParse(resolved, out PrintableHolePlacement next)
                    && (prior.XOffsetMm != next.XOffsetMm || prior.YOffsetMm != next.YOffsetMm))
                    return (target, false, resolved);
            }
        }
        if (last is { Role: "assistant", IsStreaming: false, IsError: false, TextInterruption: null }
            && !string.IsNullOrEmpty(last.PrintableRevisionTargetId)
            && string.Equals(last.PrintableRecipeOwnerId, owner.Id, StringComparison.Ordinal)
            && owner.Messages.Count >= 3)
        {
            ChatMessage request = owner.Messages[^2], target = owner.Messages[^3];
            if (request is { Role: "user", IsStreaming: false, IsError: false, TextInterruption: null }
                && request.Content is { Length: > 0 and <= 80 } incomplete
                && string.Equals(request.PrintableRecipeOwnerId, owner.Id, StringComparison.Ordinal)
                && string.Equals(request.PrintableRevisionTargetId, last.PrintableRevisionTargetId, StringComparison.Ordinal)
                && string.Equals(target.MessageId, last.PrintableRevisionTargetId, StringComparison.Ordinal)
                && IsImmediateRevisionTarget(owner, target))
            {
                var unplaced = UnplacedHole.Match(Normalize(incomplete));
                if (unplaced.Success)
                {
                    if (PrintableHoleRevision.TryParse(text, out _))
                        return (target, false, null);
                    string? resolved = ResolvePlacementAnswer(unplaced, answer);
                    if (resolved != null)
                        return (target, false, resolved);
                }
            }
        }
        if (last == null || !IsImmediateRevisionTarget(owner, last)) return default;
        bool needsPosition = !PrintableHoleRevision.IsSupportedRevision(text);
        if (needsPosition && ResolvePlacementAnswer(UnplacedHole.Match(answer), "in the center") is null)
            return default;
        return (last, needsPosition, null);
    }

    private static string? ResolvePlacementAnswer(Match unplaced, string answer)
    {
        if (!unplaced.Success) return null;
        return ResolvePlacementAnswer(unplaced.Groups["mm"].Value, unplaced.Groups["it"].Success, answer);
    }

    private static string? ResolvePlacementAnswer(string diameter, bool italian, string answer)
    {
        string? instruction = null;
        if (answer.Equals("al centro", StringComparison.OrdinalIgnoreCase)
            || answer.Equals("in the center", StringComparison.OrdinalIgnoreCase)
            || answer.Equals("in the centre", StringComparison.OrdinalIgnoreCase))
        {
            instruction = italian ? $"Aggiungi un foro passante centrato da {diameter} mm"
                : $"Add a centered {diameter} mm through hole";
        }
        else if (AnswerOffset.Match(answer) is { Success: true } offset)
        {
            string xy = offset.Groups["offset"].Value;
            instruction = italian ? $"Aggiungi un foro passante da {diameter} mm a {xy}"
                : $"Add a {diameter} mm through hole at {xy}";
        }

        // Exactly the same diameter and position bounds as a complete instruction.
        return PrintableHoleRevision.TryParse(instruction, out _) ? instruction : null;
    }

    internal static PrintableHoleRetryReceipt? CaptureHoleRetryInputs(Conversation owner, ChatMessage request)
    {
        if (EligibleBoreTarget(owner, request) is not { } target) return null;
        string requestId = ConversationBranching.EnsureMessageId(request);
        return IsUniqueMessageId(owner, requestId)
            ? new(requestId, target.MessageId!, target.PrintableStlSha256!, BoreInputsDigest(request, target))
            : null;
    }

    internal static bool RememberHolePositionRefusal(Conversation owner, ChatMessage request, ChatMessage reply,
        PrintableModelResponse result, PrintableHoleRetryReceipt? captured)
    {
        if (captured is null || result.ErrorCode != "hole_position_required" || !string.IsNullOrEmpty(result.StlBase64)
            || !string.IsNullOrEmpty(result.PreviewPngBase64) || result.RecipeJson is not null
            || reply is not { Role: "assistant", IsError: true, TextInterruption: null, Attachments.Count: 0 }
            || owner.Messages.Count < 3 || !ReferenceEquals(owner.Messages[^1], reply)
            || !ReferenceEquals(owner.Messages[^2], request)
            || EligibleBoreTarget(owner, request) is not { } target
            || !MatchesBoreRetry(owner, request, target, captured)) return false;

        reply.PrintableHoleRetry = captured;
        return true;
    }

    private static ChatMessage? EligibleBoreTarget(Conversation owner, ChatMessage request)
    {
        if (request is not { Role: "user", IsStreaming: false, IsError: false, TextInterruption: null }
            || !PrintableHoleRevision.TryParse(request.Content, out _)
            || ResolveTarget(owner, request) is not { } target
            || !IsUniqueMessageId(owner, target.MessageId)
            || target.PrintableStlSha256 is not { Length: 64 } digest || !digest.All(Uri.IsHexDigit))
            return null;
        return target;
    }

    private static bool MatchesBoreRetry(Conversation owner, ChatMessage request, ChatMessage target, PrintableHoleRetryReceipt retry) =>
        IsUniqueMessageId(owner, request.MessageId)
        && string.Equals(retry.RequestId, request.MessageId, StringComparison.Ordinal)
        && string.Equals(retry.TargetId, target.MessageId, StringComparison.Ordinal)
        && string.Equals(retry.SourceSha256, target.PrintableStlSha256, StringComparison.Ordinal)
        && string.Equals(retry.InputsSha256, BoreInputsDigest(request, target), StringComparison.Ordinal);

    private static bool IsUniqueMessageId(Conversation owner, string? id) =>
        Guid.TryParseExact(id, "N", out _)
        && owner.Messages.Count(message => string.Equals(message.MessageId, id, StringComparison.Ordinal)) == 1;

    private static string BoreInputsDigest(ChatMessage request, ChatMessage target) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Content + "\n" + target.PrintableRecipeJson)));

    internal static string DescribeCompletedRevision(string instruction, Func<string, string, string> translate)
    {
        if (PrintableReferencePhrasing.TryStandWidthRefit(instruction, out double width))
            return translate($"This separate stand copy was checked for a nominal {width:g} mm phone width. Depth and the retained opening and height were checked on the new mesh; physical fit was not verified.",
                $"Ho verificato questa copia separata per una larghezza nominale del telefono di {width:g} mm. Ho controllato profondità, apertura e altezza sulla nuova mesh; non ho verificato la vestibilità reale.");
        if (PrintableReferencePhrasing.TryStandRefit(instruction, out double thickness))
            return translate($"The front lip moved for a nominal {thickness:g} mm phone thickness. The saved stand bounds and sampled opening were checked; physical fit was not verified.",
                $"Il fermo frontale è stato riposizionato per uno spessore nominale di {thickness:g} mm. Ho verificato l’ingombro e campionato l’apertura, non la vestibilità reale.");
        if (PrintableReferencePhrasing.TryClipRefit(instruction, out double cable))
            return translate($"The channel and opening in this copy were checked for a nominal {cable:g} mm cable. Previous height scaling was kept; check physical fit before use.",
                $"Ho verificato il canale e l’apertura di questa copia per un cavo da {cable:g} mm nominali. La scala in altezza è invariata; controlla la vestibilità reale prima dell’uso.");
        if (PrintableHoleRevision.TryMoveResizeLatestBore(instruction, out PrintableHolePlacement moved))
            return translate($"The last added through hole in this copy moved to X={moved.XOffsetMm:g} Y={moved.YOffsetMm:g} mm from the bounding box center and now measures {moved.DiameterMm:g} mm.",
                $"L’ultimo foro passante aggiunto in questa copia è stato spostato a X={moved.XOffsetMm:g} Y={moved.YOffsetMm:g} mm dal centro dell’ingombro e ora misura {moved.DiameterMm:g} mm.");
        if (PrintableHoleRevision.TryMoveLatestBore(instruction, out double x, out double y))
            return translate($"The last added through hole moved to X={x:g} Y={y:g} mm from the bounding box center in this copy. Its diameter is unchanged.",
                $"L’ultimo foro passante aggiunto è stato spostato a X={x:g} Y={y:g} mm dal centro dell’ingombro in questa copia. Il diametro non è cambiato.");
        if (PrintableHoleRevision.TryResizeLatestBore(instruction, out double resized))
            return translate($"The last added through hole was resized to {resized:g} mm at the same position in this copy.",
                $"L’ultimo foro passante aggiunto è stato ridimensionato a {resized:g} mm nella stessa posizione di questa copia.");
        if (PrintableHoleRevision.IsRemoveLatestBore(instruction))
            return translate("The last added through hole was removed from this copy.",
                "L’ultimo foro passante aggiunto è stato rimosso da questa copia.");
        if (PrintableHoleRevision.TryParse(instruction, out PrintableHolePlacement placement))
            return translate($"The {placement.DiameterMm:g} mm through hole was checked at the requested position.",
                $"Foro passante da {placement.DiameterMm:g} mm verificato nella posizione richiesta.");
        if (PrintableHeightRevision.TryRelativeHeightDelta(instruction, out double delta))
        {
            double amount = Math.Abs(delta);
            return delta < 0
                ? translate($"This copy is {amount:g} mm shorter.", $"Questa copia è più bassa di {amount:g} mm.")
                : translate($"This copy is {amount:g} mm taller.", $"Questa copia è più alta di {amount:g} mm.");
        }
        if (PrintableHeightRevision.TryExactHeight(instruction, out double height))
            return translate($"The requested height of {height:g} mm was verified.",
                $"L’altezza richiesta di {height:g} mm è stata verificata.");
        if (PrintableHeightRevision.IsOriginalHeightRestore(instruction))
            return translate("The original height was restored on this copy.",
                "L’altezza iniziale è stata ripristinata in questa copia.");
        if (PrintableHeightRevision.IsHeightIncrease(instruction))
            return translate("Height increased by 10% without redrawing the object.",
                "Altezza aumentata del 10% senza ridisegnare l’oggetto.");
        return translate("A separate STL copy was created.", "È stata creata una copia separata dello STL.");
    }

    private static string Normalize(string text) => text.Trim().TrimEnd('.', '!').Trim();

    private static bool IsImmediateRevisionTarget(Conversation owner, ChatMessage target) =>
        IsSelectable(owner, target)
        && IsUniqueMessageId(owner, target.MessageId);

    internal static bool IsSelectable(Conversation owner, ChatMessage target) =>
        target.Role == "assistant" && !target.IsStreaming && !target.IsError && target.TextInterruption == null
        && owner.Messages.Contains(target)
        && string.Equals(target.PrintableRecipeOwnerId, owner.Id, StringComparison.Ordinal)
        && target.PrintableRecipeJson is { Length: > 0 and <= PrintableHeightRevision.MaximumRecipeCharacters }
        && target.Attachments?.Count(a => a?.MediaType == "model/stl") == 1;

    internal sealed record RevisionSource(Conversation Owner, string OwnerId, long Visit,
        ChatMessage Request, ChatMessage Reply, ChatMessage Target, ChatAttachment Attachment,
        string Instruction, string Recipe, string Path, string Sha256)
    {
        internal bool Matches(Conversation active, long visit)
        {
            if (!ReferenceEquals(Owner, active) || Owner.IsIncognito || Visit != visit ||
                !string.Equals(OwnerId, Owner.Id, StringComparison.Ordinal) ||
                Owner.Messages.Count < 3 || !ReferenceEquals(Owner.Messages[^1], Reply) ||
                !ReferenceEquals(Owner.Messages[^2], Request) ||
                !ReferenceEquals(ResolveTarget(Owner, Request), Target) ||
                !string.Equals(Request.Content, Instruction, StringComparison.Ordinal) ||
                !string.Equals(Target.PrintableRecipeJson, Recipe, StringComparison.Ordinal) ||
                !string.Equals(Target.PrintableStlSha256, Sha256, StringComparison.Ordinal))
                return false;

            return ReferenceEquals(Attachment, Target.Attachments.FirstOrDefault(a => a?.MediaType == "model/stl"))
                && string.Equals(Attachment.LocalPath, Path, StringComparison.Ordinal);
        }

        internal async Task<bool> VerifyAsync(Func<bool> current,
            Func<string, string, CancellationToken, Task<bool>> verify, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!current() || !await verify(Path, Sha256, ct).ConfigureAwait(false)) return false;
            ct.ThrowIfCancellationRequested();
            return current();
        }
    }

    internal static RevisionSource? CaptureRevisionSource(Conversation owner, long visit, ChatMessage request, ChatMessage reply)
    {
        if (ResolveTarget(owner, request) is not { } target || target.PrintableRecipeJson is not { } recipe ||
            target.PrintableStlSha256 is not { Length: 64 } digest || !digest.All(Uri.IsHexDigit) ||
            target.Attachments.FirstOrDefault(a => a?.MediaType == "model/stl") is not { LocalPath: { Length: > 0 } path } attachment)
            return null;

        var source = new RevisionSource(owner, owner.Id, visit, request, reply, target, attachment,
            request.Content, recipe, path, digest);
        return source.Matches(owner, visit) ? source : null;
    }

    internal static string? Resolve(Conversation owner, ChatMessage request) =>
        ResolveTarget(owner, request)?.PrintableRecipeJson;

    internal static ChatMessage? ResolveTarget(Conversation owner, ChatMessage request)
    {
        if (request.Role != "user" || !PrintableHoleRevision.IsSupportedRevision(request.Content)
            || !string.Equals(request.PrintableRecipeOwnerId, owner.Id, StringComparison.Ordinal)
            || !Guid.TryParseExact(request.PrintableRevisionTargetId, "N", out _))
            return null;

        int requestIndex = owner.Messages.IndexOf(request);
        if (requestIndex < 1) return null;
        ChatMessage[] matches = owner.Messages.Take(requestIndex)
            .Where(m => string.Equals(m.MessageId, request.PrintableRevisionTargetId, StringComparison.Ordinal)).Take(2).ToArray();
        return matches.Length == 1 && IsSelectable(owner, matches[0]) ? matches[0] : null;
    }
}
