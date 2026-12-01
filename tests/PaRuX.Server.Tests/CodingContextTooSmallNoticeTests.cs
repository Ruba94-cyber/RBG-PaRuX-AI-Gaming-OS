using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>The coding loop's "context too small" note is emitted only for a run that ends without recovering.</summary>
public sealed class CodingContextTooSmallNoticeTests
{
    [Fact]
    public void Nothing_is_emitted_when_no_condition_was_recorded()
    {
        var notice = new CodingContextTooSmallNotice();
        Assert.Null(notice.TakeFinal());
    }

    [Fact]
    public void A_recorded_note_is_emitted_once_at_the_final_outcome()
    {
        var notice = new CodingContextTooSmallNotice();
        notice.Record("Context too small for this agent: 8192 tokens");

        Assert.Equal("Context too small for this agent: 8192 tokens", notice.TakeFinal());
        Assert.Null(notice.TakeFinal());
    }

    [Fact]
    public void The_first_observation_wins_and_later_steps_do_not_replace_it()
    {
        var notice = new CodingContextTooSmallNotice();
        notice.Record("first");
        notice.Record("second");

        Assert.Equal("first", notice.TakeFinal());
    }

    [Fact]
    public void Nothing_is_emitted_again_after_the_note_was_taken()
    {
        var notice = new CodingContextTooSmallNotice();
        notice.Record("first");
        _ = notice.TakeFinal();

        notice.Record("later observation");
        Assert.Null(notice.TakeFinal());
    }

    [Fact]
    public void Recording_an_empty_note_is_rejected()
    {
        var notice = new CodingContextTooSmallNotice();
        Assert.Throws<ArgumentException>(() => notice.Record(" "));
    }
}
