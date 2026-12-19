using System.Security.Cryptography;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManagedModelUpdateBodyTests
{
    [Theory]
    [InlineData(null, 3)]
    [InlineData(null, 4)]
    [InlineData(3, 3)]
    [InlineData(3, 4)]
    public async Task Exact_bytes_are_hashed_and_reported_for_known_and_unknown_response_lengths(int? declared, int quota)
    {
        byte[] bytes = [1, 2, 3];
        using var source = new MemoryStream(bytes);
        using var target = new MemoryStream();
        var reports = new List<long>();
        string hash = await ManagedModelUpdateInstallJobService.CopyModelUpdateBodyAsync(
            source, target, declared, quota, reports.Add, default);
        Assert.Equal(bytes, target.ToArray());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), hash);
        Assert.Equal(3, Assert.Single(reports));
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData(3, 4)]
    public async Task A_body_overrun_is_detected_before_writing_the_crossing_read(int? declared, int quota)
    {
        using var source = new MemoryStream([1, 2, 3, 4, 5]);
        using var target = new MemoryStream();
        var reports = new List<long>();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ManagedModelUpdateInstallJobService.CopyModelUpdateBodyAsync(source, target, declared, quota, reports.Add, default));
        Assert.Equal(4, source.Position); // Only allowance plus one byte was read.
        Assert.Equal(0, target.Length);
        Assert.Empty(reports);
    }

    [Theory]
    [InlineData(4, 3)]
    [InlineData(null, 0)]
    [InlineData(0, 3)]
    public async Task Impossible_budgets_are_refused_before_reading_any_body(int? declared, int quota)
    {
        using var source = new MemoryStream([1, 2, 3]);
        using var target = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ManagedModelUpdateInstallJobService.CopyModelUpdateBodyAsync(source, target, declared, quota, _ => { }, default));
        Assert.Equal(0, source.Position);
        Assert.Equal(0, target.Length);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(3, 0)]
    [InlineData(3, 2)]
    public async Task Empty_or_truncated_bodies_do_not_return_a_verified_digest(int? declared, int length)
    {
        using var source = new MemoryStream(new byte[length]);
        using var target = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ManagedModelUpdateInstallJobService.CopyModelUpdateBodyAsync(source, target, declared, 5, _ => { }, default));
    }

    [Fact]
    public async Task Cancellation_before_the_first_read_cannot_write_a_partial_body()
    {
        using var source = new MemoryStream([1, 2, 3]);
        using var target = new MemoryStream();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ManagedModelUpdateInstallJobService.CopyModelUpdateBodyAsync(source, target, null, 3, _ => { }, cancellation.Token));
        Assert.Equal(0, source.Position);
        Assert.Equal(0, target.Length);
    }

    [Fact]
    public void Live_staging_admits_a_budget_before_opening_a_partial_even_without_content_length()
    {
        const string relative = "src/PaRuX.Server/ManagedModelUpdateInstallJobService.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("long? total = response.Content.Headers.ContentLength;", StringComparison.Ordinal);
        int check = view.IndexOf("AiStorageBudget.GetStatusAsync(total ?? 0)", StringComparison.Ordinal);
        int output = view.IndexOf("new FileStream(partial, FileMode.CreateNew", StringComparison.Ordinal);
        int copy = view.IndexOf("CopyModelUpdateBodyAsync(sourceStream, target, total, headroom", StringComparison.Ordinal);
        int verify = view.IndexOf("!string.Equals(actual, expected", StringComparison.Ordinal);
        int publish = view.IndexOf("File.Move(partial, destination, overwrite: false)", StringComparison.Ordinal);
        Assert.True(start >= 0 && start < check && check < output && output < copy && copy < verify && verify < publish);
    }
}
