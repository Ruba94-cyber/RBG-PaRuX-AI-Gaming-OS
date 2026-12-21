using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WindowsMlExactTokenAccountingSourceTests
{
    [Fact]
    public void Generation_measures_the_same_single_encoded_sequence_that_it_admits()
    {
        string worker = Worker();
        string generate = Between(worker, "private static async Task GenerateAsync(", "internal static string BindThinkingPreference(");
        InOrder(generate, "using Sequences sequences = tokenizer.Encode(RenderPrompt(command, tokenizer, chatTemplate));",
            "int promptTokens = ReadSinglePromptLength(sequences);", "(long)promptTokens + maxNewTokens",
            "generator.AppendTokenSequences(sequences);", "generator.GetSequence(0).SequenceEqual(sequences[0])");
        Assert.Equal(generate.IndexOf("tokenizer.Encode(", StringComparison.Ordinal), generate.LastIndexOf("tokenizer.Encode(", StringComparison.Ordinal));
        string count = Between(worker, "private static int CountPromptTokens(", "private static async Task GenerateAsync(");
        Assert.Contains("return ReadSinglePromptLength(sequences);", count);
    }

    [Fact]
    public void Only_an_observed_new_sequence_position_can_be_decoded_and_counted()
    {
        string worker = Worker();
        string generate = Between(worker, "private static async Task GenerateAsync(", "internal static string BindThinkingPreference(");
        InOrder(generate, "cancellationToken.ThrowIfCancellationRequested();", "generator.GenerateNextToken();",
            "cancellationToken.ThrowIfCancellationRequested();", "ReadAppendedToken(generator, promptTokens + generated);",
            "if (appendedToken is not int token)", "if (generator.IsDone()) break;", "throw new InvalidDataException",
            "stream.Decode(token);", "generated++;", "Type = \"delta\"", "Type = \"done\"", "Type = \"cancelled\"");
        InOrder(Between(worker, "private static int? ReadAppendedToken(", "internal static void ValidateModelLayout("),
            "generator.GetSequence(0);", "if (sequence.Length == previousLength) return null;",
            "sequence.Length != previousLength + 1 || sequence[^1] < 0", "throw new InvalidDataException", "return sequence[^1];");
    }

    private static string Worker()
    {
        const string path = "src/PaRuX.WinMlWorker/WinMlGenAiServer.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root!.FullName, path));
    }

    private static string Between(string text, string first, string last)
    {
        int begin = text.IndexOf(first, StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int end = text.IndexOf(last, begin, StringComparison.Ordinal);
        Assert.True(end > begin);
        return text[begin..end];
    }

    private static void InOrder(string text, params string[] pieces)
    {
        int position = 0;
        foreach (string piece in pieces)
        {
            int found = text.IndexOf(piece, position, StringComparison.Ordinal);
            Assert.True(found >= 0, "Missing ordered source: " + piece);
            position = found + piece.Length;
        }
    }
}
