using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatReadAloudTextTests
{
    [Theory]
    [InlineData("First.\n````text\nfirst sample\n```\nmore sample\n````\nLast.")]
    [InlineData("First.\n~~~~text\nfirst sample\n~~~\nmore sample\n~~~~~\nLast.")]
    [InlineData("First.\n```text\nfirst sample ``` on the same line\nmore sample\n```\nLast.")]
    [InlineData("First.\n```text\nfirst sample\n``` not a closing marker\nmore sample\n```\nLast.")]
    [InlineData("First.\r\n> ````text\r\n> first sample\r\n> ```\r\n> more sample\r\n> ````\r\nLast.")]
    [InlineData("First.\n```text\n<think> is an example tag, not a reasoning block\n```\nLast.")]
    [InlineData("First.\n<think>Example of an unclosed fence:\n```text\nprivate reasoning\n</think>\nLast.")]
    [InlineData("First.\n- ```text\n  first sample\n  ```\nLast.")]
    [InlineData("First.\n12) ~~~text\n    first sample\n    ~~~\nLast.")]
    [InlineData("First.\n> - ````text\n>   first sample\n>   - ````\n>   more sample\n>   ````\nLast.")]
    [InlineData("First.\n* + ~~~text\n    nested sample\n    ~~~\nLast.")]
    public void Fenced_examples_and_reasoning_are_not_spoken_or_confused_with_surrounding_prose(string markdown) =>
        Assert.Equal("First. Last.", SpeechTextPreparer.Prepare(markdown));

    [Theory]
    [InlineData("First. <think>outer <think>inner</think> outer remainder</think> Last.", "First. Last.")]
    [InlineData("First. <THINK>outer <thINK>inner</ThiNk> outer remainder", "First.")]
    [InlineData("First.\n<think>outer <think>inner</think>\n```text\nouter remainder\n</think>\nLast.", "First. Last.")]
    [InlineData("Before<think>outer<think>inner</think>remainder</think>after.", "Before after.")]
    [InlineData("First. </think> <think>private</think> Last.", "First. Last.")]
    public void Nested_reasoning_remains_silent_until_the_outermost_close(string markdown, string expected) =>
        Assert.Equal(expected, SpeechTextPreparer.Prepare(markdown));

    [Fact]
    public void An_inline_delimiter_does_not_hide_the_following_sentence()
    {
        Assert.Equal("Read word before the bell. Last.",
            SpeechTextPreparer.Prepare("Read ```word``` before the bell. Last."));
    }

    [Fact]
    public void A_list_items_inline_code_does_not_open_a_fence()
    {
        Assert.Equal("word before the bell. Last.",
            SpeechTextPreparer.Prepare("- ```word``` before the bell.\nLast."));
    }

    [Fact]
    public void Punctuation_at_the_length_limit_does_not_cut_a_decimal_as_a_sentence()
    {
        var spoken = SpeechTextPreparer.Prepare("abcdefghijklmnopqr 4.25 is the reading.", 21);
        Assert.Equal("abcdefghijklmnopqr…", spoken);
    }

    [Fact]
    public void Hard_limit_never_exceeds_budget_or_splits_an_emoji()
    {
        var spoken = SpeechTextPreparer.Prepare(new string('x', 18) + "🏮" + new string('y', 20), 20);
        Assert.Equal(new string('x', 18) + "…", spoken);
        Assert.True(spoken.Length <= 20);
        Assert.False(spoken.Any(char.IsSurrogate));
    }
}
