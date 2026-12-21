using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatSavedShotJoinTests
{
    internal static Conversation Fixture(string directory)
    {
        var owner = new Conversation();
        for (int i = 0; i < 2; i++)
        {
            string job = Id();
            var reply = new ChatMessage { Role = "assistant", MessageId = Id(), Content = $"Synthetic clip {i + 1}" };
            ChatMediaJobReconciler.BeginStep(reply, "video", false);
            ChatMediaJobReconciler.SetJobId(reply, job);
            ChatMediaJobReconciler.ApplyCompleted(reply, new ChatAttachment
            {
                Id = Id(), LocalPath = Path.Combine(directory, Id() + ".mp4"),
                FileName = $"Clip {i + 1}.mp4", MediaType = "video/mp4", SizeBytes = 120
            }, job, $"Synthetic clip {i + 1}");
            owner.Messages.Add(reply);
        }
        return owner;
    }

    private static string Id() => Guid.NewGuid().ToString("N");

    [Theory]
    [InlineData("exact")]
    [InlineData("duplicate-pick")]
    [InlineData("ambiguous-job")]
    [InlineData("ambiguous-file")]
    [InlineData("changed-row")]
    [InlineData("character-scene")]
    [InlineData("uncensored-marker")]
    [InlineData("incomplete")]
    [InlineData("other-folder")]
    [InlineData("private")]
    [InlineData("fork")]
    public void The_first_and_second_shots_are_exact_distinct_completed_ordinary_rows(string mode)
    {
        string folder = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
        var owner = Fixture(folder);
        var choices = ChatSavedShotJoin.Choices(owner, folder);
        Assert.Equal(2, choices.Count);
        if (mode == "ambiguous-job") owner.Messages.Add(new ChatMessage { Role = "assistant", MediaJobId = choices[1].Job });
        if (mode == "ambiguous-file") owner.Messages.Add(new ChatMessage { Role = "assistant", Attachments = [owner.Messages[1].Attachments[0]] });
        if (mode == "changed-row") owner.Messages[1].MessageId = Id();
        if (mode == "character-scene") owner.Messages[1].CharacterReferenceAction = "video-render";
        if (mode == "uncensored-marker") owner.Messages[1].SwitchedToUncensored = true;
        if (mode == "incomplete") owner.Messages[1].MediaJobState = ChatMediaJobReconciler.Running;
        if (mode == "other-folder") owner.Messages[1].Attachments[0].LocalPath = Path.Combine(folder,"unmanaged",Id()+".mp4");
        if (mode == "private") owner.IsIncognito = true;
        if (mode == "fork") owner.ParentConversationId = Id();
        var pair = ChatSavedShotJoin.Capture(owner, folder, choices[1], mode == "duplicate-pick" ? choices[1] : choices[0]);
        Assert.Equal(mode == "exact", pair is not null);
        if (pair is not null)
        {
            Assert.Equal(choices[1], pair.First);
            Assert.Equal(choices[0], pair.Second);
        }
    }

    [Theory]
    [InlineData(640, 352, 16, 1, 12, 0, true)]
    [InlineData(640, 352, 16000, 1000, 17, 0, true)]
    [InlineData(640, 352, 16, 1, 18, 0, false)]
    [InlineData(640, 352, 16, 1, 12, 1, false)]
    [InlineData(640, 352, 16, 1, 12, null, false)]
    [InlineData(832, 480, 16, 1, 12, 0, false)]
    [InlineData(640, 352, 24, 1, 12, 0, false)]
    [InlineData(640, 352, 16, 0, 12, 0, false)]
    public void Native_decoded_measure_must_agree_with_the_bounded_silent_short_clock(
        int width, int height, int numerator, int denominator, int frames, int? audio, bool expected)
    {
        var measured = ChatSavedShotJoin.Measure(width,height,(uint)numerator,(uint)denominator,
            TimeSpan.FromTicks(frames * TimeSpan.TicksPerSecond / 16),audio,17);
        Assert.Equal(expected,measured is not null);
        if (measured is not null) Assert.Equal(frames,measured.Frames);
    }

    [Fact]
    public void Combined_clock_is_the_exact_sum_and_has_no_profile_or_canvas_fallback()
    {
        var a = new ChatSavedShotJoin.Shape(640,352,12);
        var b = new ChatSavedShotJoin.Shape(640,352,17);
        Assert.Equal(new ChatSavedShotJoin.Shape(640,352,29), ChatSavedShotJoin.Combined(b,a));
        Assert.Null(ChatSavedShotJoin.Combined(a,b with {Height=336}));
        Assert.Null(ChatSavedShotJoin.Combined(a,b with {Frames=18}));
        Assert.Equal(b, ChatSavedShotJoin.Measure(640,352,16,1,TimeSpan.FromMilliseconds(1063),0,17));
        Assert.Null(ChatSavedShotJoin.Measure(640,352,16,1,a.Duration+TimeSpan.FromMilliseconds(2),0,17));
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("premature-end")]
    [InlineData("wrong-first")]
    [InlineData("retired")]
    [InlineData("stale-owner")]
    [InlineData("failed-second")]
    public void Only_the_visible_reviewed_owned_playback_order_can_enable_confirmation(string mode)
    {
        bool owns = true;
        var review = new ChatSavedShotJoin.PlaybackReview(() => owns);
        review.Opened(1, exact: mode != "wrong-first");
        review.Opened(2, exact: true);
        Assert.False(review.CanConfirm);
        Assert.False(review.TryPlay(2, exact:true));
        if (mode == "wrong-first")
        {
            Assert.False(review.CanPlay(1));
            return;
        }
        Assert.True(review.TryPlay(1, exact:true));
        Assert.False(review.TryPlay(1, exact:true));
        review.ObservedPlaying(2);
        review.Ended(2, exact:true);
        if (mode != "premature-end") review.ObservedPlaying(1);
        review.Ended(1, exact:true);
        if (mode == "premature-end")
        {
            Assert.False(review.CanPlay(2));
            return;
        }
        Assert.False(review.CanPlay(1));
        Assert.True(review.TryPlay(2, exact:true));
        review.ObservedPlaying(2);
        if (mode == "retired") review.Retire();
        if (mode == "stale-owner") owns = false;
        review.Ended(2, exact: mode != "failed-second");
        Assert.Equal(mode == "exact", review.CanConfirm);
        Assert.False(review.TryPlay(1, exact:true));
        Assert.False(review.TryPlay(2, exact:true));
    }

    [Fact]
    public void Chat_uses_only_explicit_reviewed_order_and_never_opens_unchecked_decoder_bytes_or_rewrites_history()
    {
        Assert.True(ChatSavedShotJoin.IsExplicitCommand("Join two saved clips"));
        Assert.True(ChatSavedShotJoin.IsExplicitCommand("Unisci due clip salvate"));
        Assert.False(ChatSavedShotJoin.IsExplicitCommand("Join two saved clips and publish"));
        DirectoryInfo? root=new(AppContext.BaseDirectory);
        while(root is not null && !File.Exists(Path.Combine(root.FullName,"PaRuX.sln"))) root=root.Parent;
        Assert.NotNull(root);
        string view=File.ReadAllText(Path.Combine(root!.FullName,"src","PaRuX.App","Views","ChatView.SavedShotJoin.cs"));
        Assert.Contains("DefaultButton = ContentDialogButton.Close",view);
        Assert.Contains("await confirm.ShowAsync() != ContentDialogResult.Primary",view);
        Assert.Contains("MediaSource.CreateFromStream(previewInputA",view);
        Assert.Contains("MediaSource.CreateFromStream(previewInputB",view);
        Assert.Contains("element.IsLoaded && element.Visibility == Visibility.Visible",view);
        Assert.Contains("review.CanConfirm && Match(playerA, shapeA) && Match(playerB, shapeB)",view);
        int decode=view.IndexOf("private static async Task<HeldShot> DecodeHeldShortShotAsync",StringComparison.Ordinal);
        int inspect=view.IndexOf("await ChatSavedShotJoin.InspectAsync(held",decode,StringComparison.Ordinal);
        int decoder=view.IndexOf("MediaClip.CreateFromFileAsync(storageFile)",inspect,StringComparison.Ordinal);
        int first=view.IndexOf("composition.Clips.Add(shotA.Clip)",decoder,StringComparison.Ordinal);
        int second=view.IndexOf("composition.Clips.Add(shotB.Clip)",first,StringComparison.Ordinal);
        int output=view.IndexOf("PrepareMediaStreamSourceTranscodeAsync",second,StringComparison.Ordinal);
        int rep=view.IndexOf("DecodeHeldShortShotAsync(stage",output,StringComparison.Ordinal);
        int publish=view.IndexOf("HistoryStore.PublishReviewedSavedShotJoin",rep,StringComparison.Ordinal);
        Assert.True(decode>=0 && inspect>decode && decoder>inspect && first>decoder && second>first && output>second && rep>output && publish>rep);
        Assert.Contains("RenameWindowsStage(stage.SafeFileHandle, final)",view);
        Assert.Contains("DiscardWindowsStage(stage.SafeFileHandle)",view);
        Assert.DoesNotContain("File.Delete",view);
        Assert.DoesNotContain("HistoryStore.Save(",view);
        Assert.DoesNotContain("PushAsync(",view);
    }
}
