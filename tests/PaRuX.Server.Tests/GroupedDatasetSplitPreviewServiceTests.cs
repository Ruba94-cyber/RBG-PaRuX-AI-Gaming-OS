using System.Text;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GroupedDatasetSplitPreviewServiceTests
{
    private const string Selected = @"C:\SyntheticFixture\dataset.jsonl";
    private static readonly byte[] Fixture = Encoding.UTF8.GetBytes(
        "{\"origin\":\"first group\"}\n{\"origin\":\"second group\"}\n{\"origin\":\"third group\"}\n");

    [Theory]
    [InlineData(@"C:\SyntheticFixture\DATA.NDJSON", true)]
    [InlineData(Selected, true)]
    [InlineData(@"C:\dataset.jsonl", false)]
    [InlineData(@"C:\maybe\..\dataset.jsonl", false)]
    [InlineData(@"C:\SyntheticFixture\dataset.csv", false)]
    [InlineData(@"C:\SyntheticFixture\dataset.jsonl:alternate", false)]
    [InlineData(@"\\example\share\dataset.jsonl", false)]
    [InlineData(@"\\?\C:\SyntheticFixture\dataset.jsonl", false)]
    [InlineData(@"C:\SyntheticFixture\NUL.jsonl", false)]
    [InlineData(@"C:\COM¹\dataset.jsonl", false)]
    [InlineData(@"C:\SyntheticFixture\CON .jsonl", false)]
    [InlineData(@"C:/SyntheticFixture/dataset.jsonl", false)]
    [InlineData("dataset.jsonl", false)]
    public void Exact_loader_shape_rejects_nonlocal_or_ambiguous_names_without_opening(string path, bool acceptable) =>
        Assert.Equal(acceptable, LocalExactDatasetRead.IsSupportedPathShape(path));

    [Fact]
    public async Task Reads_once_freezes_settings_and_returns_only_preview()
    {
        var options = new GroupedDatasetSplitRequest { SourcePath = Selected, GroupColumn = "origin" };
        int reads = 0;
        var service = new GroupedDatasetSplitPreviewService((path, _) =>
        {
            Assert.Equal(Selected, path);
            reads++;
            options.SourcePath = @"C:\Changed\wrong.jsonl";
            options.GroupColumn = "wrong";
            return Task.FromResult(Fixture);
        });
        GroupedDatasetSplitPreview result = Assert.IsType<GroupedDatasetSplitPreview>(
            await service.PreviewAsync(options, CancellationToken.None));
        Assert.Equal(1, reads);
        Assert.Equal(3, result.TotalGroups);
        Assert.Equal(3, result.Train.Rows + result.Validation.Rows + result.Test.Rows);
    }

    [Fact]
    public async Task Concurrent_preview_refuses_without_a_second_read_and_cancelled_gate_reopens()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        var service = new GroupedDatasetSplitPreviewService(async (_, ct) =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                entered.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            return Fixture;
        });
        var opts = new GroupedDatasetSplitRequest { SourcePath = Selected, GroupColumn = "origin" };
        using var cts = new CancellationTokenSource();
        Task<GroupedDatasetSplitPreview?> active = service.PreviewAsync(opts, cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(await service.PreviewAsync(opts, CancellationToken.None));
        Assert.Equal(1, reads);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
        Assert.NotNull(await service.PreviewAsync(opts, CancellationToken.None));
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Invalid_settings_refuse_before_opening_or_reading_the_input()
    {
        var service = new GroupedDatasetSplitPreviewService((_, _) => throw new Xunit.Sdk.XunitException("Loader called."));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.PreviewAsync(
            new GroupedDatasetSplitRequest { SourcePath = Selected, GroupColumn = " padded" }, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.PreviewAsync(
            new GroupedDatasetSplitRequest { SourcePath = Selected, GroupColumn = "origin", ValidationBasisPoints = 2000 },
            CancellationToken.None));
    }

    [Fact]
    public async Task Non_windows_has_no_path_based_fallback()
    {
        if (OperatingSystem.IsWindows()) return;
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() =>
            LocalExactDatasetRead.SnapshotAsync(Selected, CancellationToken.None));
    }
}
