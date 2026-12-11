using PaRuX.Server.DesktopIntegration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalSourceAggregateConsentTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-local-aggregate-");
    public void Dispose() => _root.Delete(recursive: true);

    [Theory]
    [InlineData("pause-first")]
    [InlineData("pause-resume-first")]
    [InlineData("reselect-first")]
    [InlineData("disconnect-first")]
    [InlineData("replace-later-before-read")]
    [InlineData("no-change")]
    public void Aggregate_cannot_publish_retired_earlier_selections_or_read_a_new_later_selection(string transition)
    {
        const string first = "obsidian", second = "logseq";
        string a = Notes("first"), b = Notes("second");
        var service = new DesktopIntegrationService(_root.CreateSubdirectory("state").FullName);
        var before = service.Connect(first, a);
        service.Connect(second, b);
        var reads = new List<string>();

        List<DesktopItem> observed = service.ReadAllConnected(null, DesktopReadLimits.Default, (definition, _, _) =>
        {
            reads.Add(definition.Id);
            if (definition.Id == first && transition == "replace-later-before-read")
                service.Connect(second, b);
            if (definition.Id == second)
            {
                if (transition is "pause-first" or "pause-resume-first")
                {
                    var paused = service.SetReadsPaused(first, before.SelectionRevision!.Value, true);
                    Assert.NotNull(paused);
                    if (transition == "pause-resume-first")
                        Assert.NotNull(service.SetReadsPaused(first, paused.SelectionRevision, false));
                }
                else if (transition == "reselect-first") service.Connect(first, a);
                else if (transition == "disconnect-first") service.Disconnect(first);
            }
            return [new(definition.Id, DesktopItem.KindNote, definition.Id, definition.Id, null, null, "fixture", "fixture")];
        });

        if (transition == "no-change")
            Assert.Equal(new[] { first, second }, observed.Select(x => x.SourceId));
        else
            Assert.Equal(transition == "replace-later-before-read" ? first : second, Assert.Single(observed).SourceId);
        if (transition == "replace-later-before-read") Assert.Equal(first, Assert.Single(reads));
        else Assert.Equal(new[] { first, second }, reads);

        if (transition is "pause-first" or "pause-resume-first")
            Assert.Equal(1, service.GetStatuses().Single(row => row.Id == first).LastItemCount);
    }

    [Fact]
    public void The_public_notes_read_only_returns_connected_and_unpaused_notes()
    {
        var service = new DesktopIntegrationService(_root.CreateSubdirectory("state").FullName);
        var first = service.Connect("obsidian", Notes("first"));
        service.Connect("logseq", Notes("second"));
        Assert.Equal(2, service.ReadAllConnected("notes").Count);
        Assert.NotNull(service.SetReadsPaused("obsidian", first.SelectionRevision!.Value, true));
        Assert.Equal("logseq", Assert.Single(service.ReadAllConnected("notes")).SourceId);
        Assert.Empty(service.ReadAllConnected("mail"));
    }

    private string Notes(string name)
    {
        var path = _root.CreateSubdirectory(name);
        File.WriteAllText(Path.Combine(path.FullName, name + ".md"), "# Title\nSynthetic note text.");
        return path.FullName;
    }
}
