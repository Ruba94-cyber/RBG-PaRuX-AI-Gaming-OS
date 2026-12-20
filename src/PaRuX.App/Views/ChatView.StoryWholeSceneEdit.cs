using System;
using System.Threading;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private void OnWholeSceneEditRowAdded(ChatSession.WholeSceneEditRow row)
    {
        var session = ChatSession.Current;
        // The existing visual epoch is advanced for every ConversationChanged
        // signal, including a same-owner history change before the rebuild.
        long visualRevision = Interlocked.Read(ref _dictationVisualRevision);
        ComposerAttachmentVisit? visit = Volatile.Read(ref _observedAttachmentVisit);
        if (visit is null || !ReferenceEquals(visit.Owner, row.Owner) || !session.OwnsWholeSceneEditRow(row)) return;
        _dispatcher.TryEnqueue(() =>
        {
            bool OwnsPaint() => IsLoaded && !GamingManager.Current.IsActive
                && visualRevision == Interlocked.Read(ref _dictationVisualRevision)
                && OwnsComposerVisit(row.Owner, visit) && session.OwnsWholeSceneEditRow(row);
            if (!OwnsPaint()) return;
            if (_boundedChatRenderingInitialized)
                PaintMessageAddedWindowed(row.Message, row.Owner);
            else
                PaintMessageAdded(row.Message, OwnsPaint);
        });
    }
    private void OnNumberedMotionEditRefused(ChatSession.NumberedMotionEditRefusal refusal)
    {
        var session = ChatSession.Current;
        long visualRevision = Interlocked.Read(ref _dictationVisualRevision);
        ComposerAttachmentVisit? visit = Volatile.Read(ref _observedAttachmentVisit);
        if (visit is null || !ReferenceEquals(visit.Owner, refusal.Owner) || !session.OwnsNumberedMotionEditRefusal(refusal)) return;
        ShowTransientStatus(refusal.Text, () => IsLoaded && Visibility == Microsoft.UI.Xaml.Visibility.Visible
            && visualRevision == Interlocked.Read(ref _dictationVisualRevision)
            && OwnsComposerVisit(refusal.Owner, visit) && session.OwnsNumberedMotionEditRefusal(refusal));
    }

}
