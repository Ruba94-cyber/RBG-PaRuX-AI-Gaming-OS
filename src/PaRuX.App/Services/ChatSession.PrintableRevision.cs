using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    private Task? TrySendPrintableFollowUp(string text)
    {
        Conversation owner = Conversation;
        var (target, needsPosition, resolvedInstruction) = ChatPrintableRevisionPolicy.InspectFollowUp(owner, text);
        if (target == null)
        {
            bool resize = PrintableHoleRevision.IsLatestBoreResizeIntent(text);
            if (!resize && !PrintableHoleRevision.IsRemoveLatestBore(text)) return null;
            // This exact edit never falls back to a model or to a different historical STL.
            var command = new ChatMessage { Role = "user", Content = text.Trim(), Route = RouterService.Label(RouteKind.PrintableModel) };
            var notice = new ChatMessage
            {
                Role = "assistant", IsError = true,
                Content = resize
                    ? T("To resize the last added through hole, use the immediate editable STL and a diameter from 4 to 20 mm with at most one decimal place. No change was made.",
                        "Per ridimensionare l’ultimo foro passante aggiunto, usa l’ultimo STL modificabile e un diametro da 4 a 20 mm con al massimo una cifra decimale. Non ho modificato nulla.")
                    : T("No editable STL is the immediate result in this chat. Select its STL edit action to remove its last added through hole. No change was made.",
                    "Non c’è uno STL modificabile come ultimo risultato di questa chat. Seleziona la sua azione di modifica STL per rimuovere l’ultimo foro passante aggiunto. Non ho modificato nulla.")
            };
            LastRoute = RouteKind.PrintableModel;
            owner.Messages.Add(command);
            owner.Messages.Add(notice);
            Persist();
            MessageAdded?.Invoke(command);
            MessageAdded?.Invoke(notice);
            return Task.CompletedTask;
        }
        if (!needsPosition) return RevisePrintableAsync(owner, target, resolvedInstruction ?? text);

        // A positionless hole request is a local clarification, not a call to Core or a model.
        // Keep the exact pointer so Edit/Regenerate cannot send it down another route.
        var request = new ChatMessage
        {
            Role = "user", Content = text.Trim(), Route = RouterService.Label(RouteKind.PrintableModel),
            PrintableRecipeOwnerId = owner.Id, PrintableRevisionTargetId = target.MessageId
        };
        var reply = new ChatMessage
        {
            Role = "assistant",
            PrintableRecipeOwnerId = owner.Id,
            PrintableRevisionTargetId = target.MessageId,
            Content = T(
                "Where should the hole go? No change was made. Reply “in the center” or give both coordinates, for example: X=-6 Y=3 mm. X and Y are measured from the STL bounding box center.",
                "Dove vuoi il foro? Non ho modificato lo STL. Rispondi “al centro” o indica entrambe le coordinate, per esempio: X=-6 Y=3 mm. X e Y sono misurati dal centro dell’ingombro dello STL.")
        };
        LastRoute = RouteKind.PrintableModel;
        owner.Messages.Add(request);
        owner.Messages.Add(reply);
        Persist();
        MessageAdded?.Invoke(request);
        MessageAdded?.Invoke(reply);
        return Task.CompletedTask;
    }

    internal Task<bool> RevisePrintableAsync(Conversation owner, ChatMessage target, string instruction,
        Func<bool>? stillOwned = null)
    {
        bool CanStart() => (stillOwned?.Invoke() ?? true)
            && !IsBusy && !_characterIntake && ReferenceEquals(owner, Conversation);
        if (!CanStart() || !PrintableHoleRevision.IsSupportedRevision(instruction)
            || !ChatPrintableRevisionPolicy.IsSelectable(owner, target))
            return Task.FromResult(false);

        string selectedInstruction = instruction.Trim();
        var request = new ChatMessage
        {
            Role = "user", Content = selectedInstruction, Route = RouterService.Label(RouteKind.PrintableModel),
            PrintableRecipeOwnerId = owner.Id,
            PrintableRevisionTargetId = ConversationBranching.EnsureMessageId(target)
        };
        owner.Messages.Add(request);
        if (ChatPrintableRevisionPolicy.Resolve(owner, request) == null)
        {
            owner.Messages.Remove(request);
            return Task.FromResult(false);
        }

        LastRoute = RouteKind.PrintableModel;
        MessageAdded?.Invoke(request);

        // Message observers can reenter Chat synchronously. Never let a different
        // conversation or newly inserted request become the implicit turn owner.
        // Leave the already announced message alone if admission was lost.
        if (!CanStart()
            || !ReferenceEquals(owner.Messages.LastOrDefault(item => item.Role == "user"), request)
            || !string.Equals(request.Content, selectedInstruction, StringComparison.Ordinal)
            || !ReferenceEquals(ChatPrintableRevisionPolicy.ResolveTarget(owner, request), target))
            return Task.FromResult(false);
        return RunPrintableRevisionAsync();
    }

    private async Task<bool> RunPrintableRevisionAsync()
    {
        await RunTurnAsync(RouteKind.PrintableModel, oneShotSkillId: null, forcedModelRoute: null);
        return true;
    }

    private async Task<PrintableModelResponse> DesignOrRevisePrintableAsync(Conversation owner, ChatMessage request, CancellationToken ct)
    {
        if (request.PrintableRevisionTargetId == null)
            return await PrintableModelClient.Current.DesignAsync(request.Content, ct);

        string instruction = request.Content;
        ChatMessage? target = ChatPrintableRevisionPolicy.ResolveTarget(owner, request);
        string? recipe = target?.PrintableRecipeJson;
        if (target is null || recipe is null) return Unavailable();

        // Recipe and attachment selection also support historical previews. Neither proves
        // that this chat still owns the exact original bytes needed for a revision.
        string? receipt = target.PrintableStlSha256;
        if (string.IsNullOrEmpty(receipt))
            return new PrintableModelResponse
            {
                ErrorCode = "invalid_recipe",
                Error = T(
                    "This STL has no verification receipt for the original file, so it remains read-only. No change was made.",
                    "Questo STL è in sola lettura perché manca la verifica del file originale. Non ho modificato nulla.")
            };
        ChatAttachment? attachment = target.Attachments.SingleOrDefault(a => a?.MediaType == "model/stl");
        string? path = attachment?.LocalPath;
        if (string.IsNullOrEmpty(path) || !await Task.Run(() =>
            PrintableStlViewport.VerifyGeneratedReceipt(AppPaths.GeneratedModelsDir, path, receipt, ct), ct))
            return Unavailable();
        ct.ThrowIfCancellationRequested();
        if (!ReferenceEquals(owner, Conversation)
            || !ReferenceEquals(target, ChatPrintableRevisionPolicy.ResolveTarget(owner, request))
            || !string.Equals(instruction, request.Content, StringComparison.Ordinal)
            || !string.Equals(recipe, target.PrintableRecipeJson, StringComparison.Ordinal)
            || !string.Equals(path, attachment?.LocalPath, StringComparison.Ordinal)
            || !string.Equals(receipt, target.PrintableStlSha256, StringComparison.Ordinal)
            || !ReferenceEquals(attachment, target.Attachments.SingleOrDefault(a => a?.MediaType == "model/stl")))
            return Unavailable();

        PrintableModelResponse result = await PrintableModelClient.Current.DesignAsync(instruction, ct, recipe, receipt);
        result.Error = result.ErrorCode switch
        {
            "revision_receipt_required" => T(result.Error, "Seleziona uno STL con il file originale verificato. Nessuna modifica effettuata."),
            "revision_receipt_changed" => T(result.Error, "La geometria salvata non riproduce lo STL selezionato. Nessuna copia creata."),
            _ => result.Error
        };
        return result;

        static PrintableModelResponse Unavailable() => new()
        {
            ErrorCode = "invalid_recipe",
            Error = "The selected editable geometry is no longer available or does not match the saved STL in this chat."
        };
    }
}
