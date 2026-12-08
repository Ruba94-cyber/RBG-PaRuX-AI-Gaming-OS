using System;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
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
