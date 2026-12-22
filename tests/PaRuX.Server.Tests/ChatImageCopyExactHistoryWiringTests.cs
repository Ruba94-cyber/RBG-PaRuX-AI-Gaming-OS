using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageCopyExactHistoryWiringTests
{
    [Fact]
    public void Ordinary_image_copy_holds_a_create_only_output_and_never_uses_unconditional_history_save()
    {
        string session = Read("ChatSession.ImageCrop.cs");
        string method = Between(session, "private async Task<bool> SaveChatImageCopyAsync(", "internal sealed record ReviewedAttachedVideoCopy");
        Ordered(method, "ConversationRevision == visit", "HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true)",
            "DocumentFileIntake.OpenWindowsStage(path)", "DocumentFileIntake.VerifyWindowsHandle(stage.SafeFileHandle, path)",
            "await stage.WriteAsync", "HistoryStore.SaveReviewedChatImageCopy(owner, checkpoint",
            "committed = true", "owner.Messages.Add(copy)", "if (!committed) DocumentFileIntake.DiscardWindowsStage(stage.SafeFileHandle)",
            "HistoryStore.MatchesDeferredStoryboardExport(saved)", "PushAsync(saved, OwnsPublication)",
            "if (OwnsPublication()) MessageAdded?.Invoke(copy)");
        Assert.DoesNotContain("PublishMediaCopy(", method);
        Assert.DoesNotContain("HistoryStore.Save(owner)", method);
        Assert.DoesNotContain("File.Delete", method);
        string admission = Read("DocumentFileIntake.cs");
        string creation = Between(admission, "internal static FileStream OpenWindowsStage(", "internal static bool RenameWindowsStage(");
        Assert.Contains("createNew = 1", creation);
        Assert.Contains("genericWrite | delete | readAttributes", creation);
        Assert.Contains("0, IntPtr.Zero, createNew", creation); // Exclusive sharing.
        Assert.Contains("SetFileInformationByHandle(handle, 4 /* FileDispositionInfo */", admission);
        // Existing picked-video and frame publishing remains separate.
        Assert.Contains("PublishMediaCopy(owner, copy, notice, () => CanSavePickedMediaCopy(owner), ownsReview)", session);
    }

    [Fact]
    public void Save_reviewed_image_copy_is_an_exact_append_to_the_existing_history_identity()
    {
        string history = Read("HistoryStore.cs");
        string method = Between(history, "internal static DateTime? SaveReviewedChatImageCopy(", "internal static DateTime? SaveStoryboardStillCopy(");
        Ordered(method, "messages.Count == savedMessages.Count",
            "MatchesNamedStoryboardEditableHistory(owner, checkpoint)", "ReferenceEquals(attachment, original)",
            "CloneConversation(owner)", "staged.Messages.Add(copy)",
            "SaveCore(staged, localCheckpoint: false, checkpoint", "candidate.Messages.Count == durable.Messages.Count + 1",
            "retainSupersededPath: false, confirmExactWrite: Owns, deferSync: deferSync");
        Assert.DoesNotContain("requireMissingConversation", method);
        Assert.DoesNotContain("ConversationSyncClient.Current.PushAsync", method);
    }

    private static string Between(string text, string first, string last)
    {
        int start = text.IndexOf(first, StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = text.IndexOf(last, start, StringComparison.Ordinal);
        Assert.True(end > start);
        return text[start..end];
    }

    private static void Ordered(string text, params string[] pieces)
    {
        int offset = 0;
        foreach (string piece in pieces)
        {
            int next = text.IndexOf(piece, offset, StringComparison.Ordinal);
            Assert.True(next >= 0, $"Missing ordered source check: {piece}");
            offset = next + piece.Length;
        }
    }

    private static string Read(string name)
    {
        string path = Path.Combine("src", "PaRuX.App", "Services", name);
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, path))) directory = directory.Parent;
        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory.FullName, path));
    }
}
