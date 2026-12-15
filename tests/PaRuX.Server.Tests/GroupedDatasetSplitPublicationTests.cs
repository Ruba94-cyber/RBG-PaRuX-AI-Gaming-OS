using System.Security.Cryptography;
using System.Text;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GroupedDatasetSplitPublicationTests
{
    private static GroupedDatasetSplitPlanner.Plan Prepare() => GroupedDatasetSplitPlanner.Prepare(
        Encoding.UTF8.GetBytes("{\"batch\":\"a\",\"text\":\"first\"}\r\n"
            + "{\"batch\":\"b\",\"text\":\"second\"}\r\n"
            + "{\"batch\":\"a\",\"text\":\"third\"}\r\n"
            + "{\"batch\":\"c\",\"text\":\"fourth\"}\r\n"),
        new GroupedDatasetSplitRequest { SourcePath = @"C:\test\fixture.jsonl", GroupColumn = "batch",
            TrainBasisPoints = 6000, ValidationBasisPoints = 2000 }, default);

    [Fact]
    public void Writes_exact_reviewed_partition_bytes_in_source_order()
    {
        var plan = Prepare();
        using var directory = new FixtureDirectory();
        GroupedDatasetSplitPublication.WriteReviewed(plan, plan.Preview.PreviewSha256, (name, write) =>
        {
            using FileStream output = File.Open(Path.Combine(directory.Path, name), FileMode.CreateNew);
            write(output);
        }, default);
        Assert.Equal(3, Directory.GetFiles(directory.Path).Length);
        foreach (var (name, partition) in new[] { ("train.jsonl", plan.Train), ("validation.jsonl", plan.Validation), ("test.jsonl", plan.Test) })
        {
            byte[] bytes = File.ReadAllBytes(Path.Combine(directory.Path, name));
            Assert.Equal(partition.Evidence.Bytes, bytes.LongLength);
            Assert.Equal(partition.Evidence.Sha256, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
            Assert.Equal(partition.Lines.Select(row => Encoding.UTF8.GetString(row.Span)),
                Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        }
        var whole = new[] { plan.Train, plan.Validation, plan.Test }.Single(p => p.Lines.Count == 2);
        Assert.Contains("first", Encoding.UTF8.GetString(whole.Lines[0].Span));
        Assert.Contains("third", Encoding.UTF8.GetString(whole.Lines[1].Span));
    }

    [Fact]
    public void Changed_review_or_cancelled_request_never_calls_staging()
    {
        var plan = Prepare();
        int calls = 0;
        void Stage(string _, Action<Stream> __) => calls++;
        Assert.Throws<InvalidDataException>(() => GroupedDatasetSplitPublication.WriteReviewed(plan, new string('0', 64), Stage, default));
        Assert.Throws<OperationCanceledException>(() =>
            GroupedDatasetSplitPublication.WriteReviewed(plan, plan.Preview.PreviewSha256, Stage, new CancellationToken(true)));
        Assert.Throws<InvalidDataException>(() =>
            GroupedDatasetSplitPublication.WriteReviewed(plan with { Train = plan.Test }, plan.Preview.PreviewSha256, Stage, default));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void Missing_or_repeated_members_cannot_be_ready_for_activation()
    {
        var plan = Prepare();
        Assert.Throws<InvalidDataException>(() =>
            GroupedDatasetSplitPublication.WriteReviewed(plan, plan.Preview.PreviewSha256, (_, _) => { }, default));
        Assert.Throws<InvalidDataException>(() =>
            GroupedDatasetSplitPublication.WriteReviewed(plan, plan.Preview.PreviewSha256, (_, write) =>
            {
                write(Stream.Null);
                write(Stream.Null);
            }, default));
    }

    private sealed class FixtureDirectory : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("px-grouped-publication-");
        internal string Path => _root.FullName;
        public void Dispose() => _root.Delete(recursive: true);
    }
}
