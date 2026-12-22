using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DesktopRetainedPredecessorPrivacyTests
{
    [Fact]
    public void Branch_retention_refuses_hidden_previous_rows_before_writing()
    {
        string directory = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(directory, "CLAUDE.md")))
        {
            directory = Directory.GetParent(directory)?.FullName
                ?? throw new InvalidOperationException("Repository root not found.");
        }
        string source = File.ReadAllText(Path.Combine(directory, "src", "PaRuX.App", "Services", "HistoryStore.cs"));
        int load = source.IndexOf("private static Conversation? LoadExisting(", StringComparison.Ordinal);
        int next = source.IndexOf("private static", load + 1, StringComparison.Ordinal);
        string previous = source[load..next];
        int gate = previous.IndexOf("!DesktopChatWireHistory.HasShareablePrivacyMarker(json)", StringComparison.Ordinal);
        int refusal = previous.IndexOf("throw new InvalidDataException", StringComparison.Ordinal);
        int parse = previous.IndexOf("JsonSerializer.Deserialize<Conversation>", StringComparison.Ordinal);
        Assert.True(gate >= 0 && refusal > gate && parse > refusal);
        Assert.Contains("previous = LoadExisting(connection, candidate.Id, guardedWrite);", source);
        Assert.Contains("prunedBranches = RetainSupersededPath(candidate, previous);", source);
    }
}
