using System;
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
        var (target, needsPosition) = ChatPrintableRevisionPolicy.InspectFollowUp(owner, text);
        if (target == null) return null;
        if (!needsPosition) return RevisePrintableAsync(owner, target, text);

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
            Content = T(
                "Where should the hole go? No change was made. For a centered through hole, use the centered-hole action on the STL above and enter the diameter. Other positions are not supported yet.",
                "Dove vuoi il foro? Non ho modificato lo STL. Per un foro passante al centro, usa l’azione per il foro centrato sullo STL qui sopra e inserisci il diametro. Le altre posizioni non sono ancora supportate.")
        };
        LastRoute = RouteKind.PrintableModel;
        owner.Messages.Add(request);
        owner.Messages.Add(reply);
        Persist();
        MessageAdded?.Invoke(request);
        MessageAdded?.Invoke(reply);
        return Task.CompletedTask;
    }

    internal Task<bool> RevisePrintableAsync(Conversation owner, ChatMessage target, string instruction)
    {
        if (IsBusy || _characterIntake || !ReferenceEquals(owner, Conversation)
            || !PrintableHoleRevision.IsSupportedRevision(instruction)
            || !ChatPrintableRevisionPolicy.IsSelectable(owner, target))
            return Task.FromResult(false);

        var request = new ChatMessage
        {
            Role = "user", Content = instruction.Trim(), Route = RouterService.Label(RouteKind.PrintableModel),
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
        return RunPrintableRevisionAsync();
    }

    private async Task<bool> RunPrintableRevisionAsync()
    {
        await RunTurnAsync(RouteKind.PrintableModel, oneShotSkillId: null, forcedModelRoute: null);
        return true;
    }

    private Task<PrintableModelResponse> DesignOrRevisePrintableAsync(Conversation owner, ChatMessage request, CancellationToken ct)
    {
        if (request.PrintableRevisionTargetId == null)
            return PrintableModelClient.Current.DesignAsync(request.Content, ct);

        string? recipe = ChatPrintableRevisionPolicy.Resolve(owner, request);
        return recipe == null
            ? Task.FromResult(new PrintableModelResponse
                { ErrorCode = "invalid_recipe", Error = "The selected editable geometry is no longer available in this chat." })
            : PrintableModelClient.Current.DesignAsync(request.Content, ct, recipe);
    }
}
