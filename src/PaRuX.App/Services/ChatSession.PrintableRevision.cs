using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    private Task? TrySendPrintableFollowUp(string text, bool incompatibleInput = false)
    {
        Conversation owner = Conversation;
        var (target, needsPosition, resolvedInstruction) = ChatPrintableRevisionPolicy.InspectFollowUp(owner, text);
        bool refit = PrintableReferencePhrasing.IsClipRefitIntent(text);
        bool standRefit = PrintableReferencePhrasing.IsStandRefitIntent(text);
        bool moveResize = PrintableHoleRevision.IsLatestBoreMoveResizeIntent(text);
        if (target == null || (refit && (incompatibleInput || !PrintableReferencePhrasing.TryClipRefit(text, out _)))
            || (standRefit && (incompatibleInput || !PrintableReferencePhrasing.TryStandRefit(text, out _)
                && !PrintableReferencePhrasing.TryStandWidthRefit(text, out _)))
            || (moveResize && (incompatibleInput || !PrintableHoleRevision.TryMoveResizeLatestBore(text, out _))))
        {
            bool resize = PrintableHoleRevision.IsLatestBoreResizeIntent(text);
            bool move = PrintableHoleRevision.IsLatestBoreMoveIntent(text);
            if (!refit && !standRefit && !resize && !move && !moveResize && !PrintableHoleRevision.IsRemoveLatestBore(text)) return null;
            // This exact edit never falls back to a model or to a different historical STL.
            var command = new ChatMessage { Role = "user", Content = text.Trim(), Route = RouterService.Label(RouteKind.PrintableModel) };
            var notice = new ChatMessage
            {
                Role = "assistant", IsError = true,
                Content = refit
                    ? T("Use the immediate editable reference clip and a cable diameter from 4 to 14 mm with at most one decimal place. Send the edit by itself, without attachments or another tool. No change was made.",
                        "Usa l’ultima clip di riferimento modificabile e un diametro da 4 a 14 mm con al massimo una cifra decimale. Invia la modifica da sola, senza allegati o altri strumenti. Non ho modificato nulla.")
                    : standRefit
                    ? T("Use the immediate editable reference phone stand and give either a phone width of 55–100 mm or a thickness of 5–18 mm. Send the edit by itself, without attachments or another tool. No change was made.",
                        "Usa l’ultimo supporto per telefono di riferimento modificabile e indica solo una larghezza di 55–100 mm o uno spessore di 5–18 mm. Invia la modifica da sola, senza allegati o altri strumenti. Non ho modificato nulla.")
                    : moveResize
                    ? T("Use the immediate editable phone stand. Enter X and Y in mm from the bounding box center and a 4–20 mm diameter. Send the edit by itself, without attachments or another tool. No change was made.",
                        "Usa l’ultimo supporto per telefono modificabile. Indica X e Y in mm dal centro dell’ingombro e un diametro da 4 a 20 mm. Invia la modifica da sola, senza allegati o altri strumenti. Non ho modificato nulla.")
                    : move
                    ? T("To move the last added through hole, use the immediate editable STL and enter X and Y in mm from its bounding box center. No change was made.",
                        "Per spostare l’ultimo foro passante aggiunto, usa l’ultimo STL modificabile e indica X e Y in mm dal centro dell’ingombro. Non ho modificato nulla.")
                    : resize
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
        bool ordinaryOnly = PrintableHoleRevision.IsLatestBoreMoveResizeIntent(instruction)
            || PrintableReferencePhrasing.IsStandRefitIntent(instruction);
        bool CanStart() => (stillOwned?.Invoke() ?? true) && (!ordinaryOnly || !owner.IsIncognito)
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

    private static Task<bool> VerifyPrintableRevisionFileAsync(string path, string receipt, CancellationToken ct) =>
        Task.Run(() => PrintableStlViewport.VerifyGeneratedReceipt(AppPaths.GeneratedModelsDir, path, receipt, ct), ct);

    private async Task<PrintableModelResponse> DesignOrRevisePrintableAsync(ChatMessage request,
        ChatPrintableRevisionPolicy.RevisionSource? source, bool boundRevision, CancellationToken ct)
    {
        if (!boundRevision)
            return await PrintableModelClient.Current.DesignAsync(request.Content, ct);

        if (source is null || !await source.VerifyAsync(() => source.Matches(Conversation, ConversationRevision),
            VerifyPrintableRevisionFileAsync, ct).ConfigureAwait(false))
            return new PrintableModelResponse
            {
                ErrorCode = "invalid_recipe",
                Error = "The selected editable geometry is no longer available or does not match the saved STL in this chat."
            };

        PrintableModelResponse result = await PrintableModelClient.Current.DesignAsync(source.Instruction, ct,
            source.Recipe, source.Sha256).ConfigureAwait(false);
        result.Error = result.ErrorCode switch
        {
            "stand_width_unchanged" => T(result.Error, "La larghezza nominale è già quella richiesta. Non ho creato copie."),
            "stand_width_unverified" => T(result.Error, "Non ho potuto verificare la nuova larghezza e la geometria conservata. Non ho creato copie."),
            "stand_refit_invalid_thickness" => T(result.Error, "Indica una larghezza da 55 a 100 mm o uno spessore da 5 a 18 mm con al massimo una cifra decimale."),
            "stand_refit_unavailable" => T(result.Error, "Posso adattare solo un supporto di riferimento senza fori o altri elementi aggiunti. Non ho creato copie."),
            "stand_refit_unchanged" => T(result.Error, "Lo spessore nominale è già quello richiesto. Non ho creato copie."),
            "stand_refit_unverified" => T(result.Error, "Non ho potuto verificare l’apertura modificata e le dimensioni originali. Non ho creato copie."),
            "revision_receipt_required" => T(result.Error, "Seleziona uno STL con il file originale verificato. Nessuna modifica effettuata."),
            "revision_receipt_changed" => T(result.Error, "La geometria salvata non riproduce lo STL selezionato. Nessuna copia creata."),
            "clip_refit_invalid_diameter" => T(result.Error, "Indica un diametro da 4 a 14 mm con al massimo una cifra decimale."),
            "clip_refit_unavailable" => T(result.Error, "Posso adattare soltanto la clip di riferimento senza altre aggiunte. Nessuna copia creata."),
            "clip_refit_unchanged" => T(result.Error, "Questa clip è già impostata per il diametro richiesto. Nessuna copia creata."),
            "clip_refit_unverified" => T(result.Error, "Non ho potuto verificare il canale, l’apertura e le dimensioni. Nessuna copia creata."),
            "hole_move_resize_invalid" => T(result.Error, "Indica X e Y in mm dal centro dell’ingombro e un diametro da 4 a 20 mm."),
            "hole_move_resize_unchanged" => T(result.Error, "Scegli un nuovo diametro e una nuova posizione oppure usa il comando per il solo spostamento."),
            "hole_move_resize_unavailable" => T(result.Error, "Non ho potuto confermare l’ultimo foro passante su un supporto per telefono di riferimento."),
            "hole_move_resize_clearance" => T(result.Error, "Non ho potuto verificare il diametro richiesto e lo spessore del materiale nella nuova posizione. Nessuna copia creata."),
            "hole_move_invalid_position" => T(result.Error, "Indica X e Y in mm dal centro dell’ingombro dello STL."),
            "hole_move_unavailable" => T(result.Error, "Non ho potuto confermare l’ultimo foro passante su questo STL di riferimento."),
            "hole_move_unchanged" => T(result.Error, "L’ultimo foro passante è già in questa posizione. Nessuna copia creata."),
            "hole_move_overlap" => T(result.Error, "La nuova posizione è troppo vicina a quella precedente per verificare lo spostamento. Nessuna copia creata."),
            "hole_move_clearance" => T(result.Error, "Non ho potuto verificare lo stesso foro nella nuova posizione. Nessuna copia creata."),
            "hole_move_unverified" => T(result.Error, "Non ho potuto verificare lo spostamento e il ripristino del materiale. Nessuna copia creata."),
            _ => result.Error
        };
        return result;
    }
}
