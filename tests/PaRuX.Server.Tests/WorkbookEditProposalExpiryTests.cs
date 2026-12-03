using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server.DesktopIntegration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkbookEditProposalExpiryTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "parux-review-expiry-" + Guid.NewGuid().ToString("N"));
    private readonly DocumentWriteService _documents;
    private readonly SplitClock _clock = new();

    public WorkbookEditProposalExpiryTests()
    {
        Directory.CreateDirectory(_folder);
        _documents = new DocumentWriteService(Path.Combine(_folder, "state"));
        _documents.SetOutputFolder(_folder);
        _documents.WriteWorkbook("source.xlsx", Workbook("old"));
    }

    [Fact]
    public void WallClockJumpsDoNotChangeTheReviewLifetimeAndBoundaryIsExclusive()
    {
        var proposals = new WorkbookEditProposalService(_documents, _clock);
        var original = Propose(proposals);
        _clock.UtcNow += TimeSpan.FromDays(2);
        Assert.Equal(original.Id, Assert.Single(proposals.List("chat")).Id);

        _clock.Elapsed += TimeSpan.FromMinutes(30) - TimeSpan.FromMilliseconds(1);
        _clock.UtcNow -= TimeSpan.FromDays(4);
        Assert.Equal(original.Id, Assert.Single(proposals.List("chat")).Id);

        _clock.Elapsed += TimeSpan.FromMilliseconds(1);
        Assert.Throws<KeyNotFoundException>(() => proposals.Save("chat", original.Id));
        Assert.False(File.Exists(Path.Combine(_folder, "result.xlsx")));
        Assert.Empty(proposals.List("chat"));
        Assert.NotEqual(original.Id, Propose(proposals).Id);
    }

    [Fact]
    public void SuccessfulTurnDoesNotRestartAnExpiringReview()
    {
        var proposals = new WorkbookEditProposalService(_documents, _clock);
        var preview = Propose(proposals, "turn");
        _clock.Elapsed += TimeSpan.FromMinutes(29);
        proposals.CompleteTurn("turn", true);
        Assert.Equal(preview.Id, Assert.Single(proposals.List("chat")).Id);

        _clock.Elapsed += TimeSpan.FromMinutes(1);
        Assert.False(proposals.Delete("chat", preview.Id));
        Assert.Empty(proposals.List("chat"));
    }

    [Fact]
    public void SingletonActivatesWithoutARegisteredClock()
    {
        using var provider = new ServiceCollection()
            .AddSingleton(_documents)
            .AddSingleton<WorkbookEditProposalService>()
            .BuildServiceProvider();
        var proposals = provider.GetRequiredService<WorkbookEditProposalService>();
        Assert.Same(proposals, provider.GetRequiredService<WorkbookEditProposalService>());
        Assert.Equal(Propose(proposals).Id, Assert.Single(proposals.List("chat")).Id);
    }

    private static WorkbookEditProposal Propose(WorkbookEditProposalService proposals, string? turnId = null)
        => proposals.Propose("chat", "source.xlsx", "result.xlsx", Workbook("new"), CancellationToken.None, turnId);

    private static WorkbookContent Workbook(string value) => new()
    {
        Sheets = { new WorkbookSheet { Name = "Sheet1",
            StructuredCells = { new WorkbookCell { Reference = "A1", Value = value, DataType = "string" } } } }
    };

    private sealed class SplitClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);
        public TimeSpan Elapsed { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => (long)Elapsed.TotalMilliseconds;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
