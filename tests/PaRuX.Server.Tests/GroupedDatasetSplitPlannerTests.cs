using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GroupedDatasetSplitPlannerTests
{
    private static GroupedDatasetSplitRequest Options(int seed = 42, string column = "origin", int validation = 2000) =>
        new() { GroupColumn = column, Seed = seed, TrainBasisPoints = 6000, ValidationBasisPoints = validation };

    private static byte[] Rows(params string[] keys) => Encoding.UTF8.GetBytes(string.Join('\n',
        keys.Select((k, i) => JsonSerializer.Serialize(new { origin = k, sample = i }))) + "\n");

    [Fact]
    public void Assigns_every_row_preserving_each_exact_whole_group_and_publishes_no_raw_rows()
    {
        string[] keys = ["Case", "second", "Case", "case", "third", "second", "fourth", "é", "e\u0301", "é"];
        byte[] input = Rows(keys);
        var plan = GroupedDatasetSplitPlanner.Prepare(input, Options(), CancellationToken.None);
        Assert.Equal(keys.Length, plan.Preview.SourceRows);
        Assert.Equal(keys.Distinct(StringComparer.Ordinal).Count(), plan.Preview.TotalGroups);
        var ownership = new Dictionary<string, int>(StringComparer.Ordinal);
        var recovered = new HashSet<int>();
        GroupedDatasetSplitPlanner.Partition[] partitions = [plan.Train, plan.Validation, plan.Test];
        for (int index = 0; index < partitions.Length; index++)
        {
            var partition = partitions[index];
            using var output = new MemoryStream();
            var localKeys = new HashSet<string>(StringComparer.Ordinal);
            int previous = -1;
            foreach (ReadOnlyMemory<byte> record in partition.Lines)
            {
                output.Write(record.Span);
                output.WriteByte((byte)'\n');
                using var row = JsonDocument.Parse(record);
                string key = row.RootElement.GetProperty("origin").GetString()!;
                int sample = row.RootElement.GetProperty("sample").GetInt32();
                Assert.True(sample > previous);
                previous = sample;
                Assert.True(recovered.Add(sample));
                if (ownership.TryGetValue(key, out int already)) Assert.Equal(index, already);
                else ownership.Add(key, index);
                localKeys.Add(key);
            }
            Assert.NotEmpty(localKeys);
            Assert.Equal(localKeys.Count, partition.Evidence.Groups);
            Assert.Equal(partition.Lines.Count, partition.Evidence.Rows);
            Assert.Equal(output.Length, partition.Evidence.Bytes);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(output.ToArray())).ToLowerInvariant(), partition.Evidence.Sha256);
        }
        Assert.Equal(keys.Length, recovered.Count);
        Assert.Equal(plan.Preview.TotalGroups, ownership.Count);
        string response = JsonSerializer.Serialize(plan.Preview);
        Assert.DoesNotContain("\"origin\"", response);
        Assert.DoesNotContain("\"sample\"", response);
        Assert.DoesNotContain("\"second\"", response);
    }

    [Fact]
    public void Exact_receipt_binds_raw_source_column_seed_fractions_and_emitted_bytes()
    {
        byte[] data = Encoding.UTF8.GetBytes("{\"origin\":\"A\",\"also\":\"A\",\"p\":\"x\"}\r\n"
            + "{\"origin\":\"B\",\"also\":\"B\",\"p\":\"y\"}\r\n{\"origin\":\"C\",\"also\":\"C\",\"p\":\"z\"}");
        var prior = GroupedDatasetSplitPlanner.Prepare(data, Options(), CancellationToken.None);
        var repeat = GroupedDatasetSplitPlanner.Prepare(data, Options(), CancellationToken.None);
        Assert.True(repeat.MatchesReviewedSha256(prior.Preview.PreviewSha256.ToUpperInvariant()));
        Assert.False(repeat.MatchesReviewedSha256(null));
        Assert.Equal(prior.Preview.SourceSha256, repeat.Preview.SourceSha256);
        Assert.Equal(prior.Preview.Train.Sha256, repeat.Preview.Train.Sha256);
        Assert.All(prior.Train.Lines, line => Assert.DoesNotContain((byte)'\r', line.ToArray()));
        Assert.False(GroupedDatasetSplitPlanner.Prepare(data, Options(seed: 43), CancellationToken.None)
            .MatchesReviewedSha256(prior.Preview.PreviewSha256));
        Assert.False(GroupedDatasetSplitPlanner.Prepare(data, Options(column: "also"), CancellationToken.None)
            .MatchesReviewedSha256(prior.Preview.PreviewSha256));
        Assert.False(GroupedDatasetSplitPlanner.Prepare(data, Options(validation: 1000), CancellationToken.None)
            .MatchesReviewedSha256(prior.Preview.PreviewSha256));
        byte[] changed = data.ToArray();
        changed[Array.IndexOf(changed, (byte)'x')] = (byte)'w';
        Assert.False(GroupedDatasetSplitPlanner.Prepare(changed, Options(), CancellationToken.None)
            .MatchesReviewedSha256(prior.Preview.PreviewSha256));
        Array.Fill(data, (byte)'X');
        Assert.NotEmpty(prior.Train.Lines);
        Assert.All(prior.Train.Lines, line => Assert.Equal((byte)'{', line.Span[0]));
    }

    [Fact]
    public void Identical_bytes_from_a_different_selected_path_do_not_reuse_the_review_receipt()
    {
        byte[] data = Rows("fixture-a", "fixture-b", "fixture-c");
        var request = Options();
        request.SourcePath = @"C:\synthetic\first.ndjson";
        var first = GroupedDatasetSplitPlanner.Prepare(data, request, default);
        Assert.True(GroupedDatasetSplitPlanner.Prepare(data, request, default)
            .MatchesReviewedSha256(first.Preview.PreviewSha256));

        request.SourcePath = @"C:\synthetic\second.ndjson";
        var second = GroupedDatasetSplitPlanner.Prepare(data, request, default);
        Assert.False(second.MatchesReviewedSha256(first.Preview.PreviewSha256));
        Assert.Equal(first.Preview.SourceSha256, second.Preview.SourceSha256);
        Assert.Equal(first.Preview.Train.Sha256, second.Preview.Train.Sha256);
        Assert.Equal(first.Preview.Validation.Sha256, second.Preview.Validation.Sha256);
        Assert.Equal(first.Preview.Test.Sha256, second.Preview.Test.Sha256);
        Assert.DoesNotContain("synthetic", JsonSerializer.Serialize(second.Preview));
    }

    [Fact]
    public void Seed_reorders_equal_sized_groups_without_changing_group_conservation()
    {
        byte[] data = Rows(Enumerable.Range(0, 12).Select(i => "group-" + i).ToArray());
        var a = GroupedDatasetSplitPlanner.Prepare(data, Options(42), CancellationToken.None);
        var b = GroupedDatasetSplitPlanner.Prepare(data, Options(43), CancellationToken.None);
        Assert.Equal(a.Preview.Train.Groups, b.Preview.Train.Groups);
        Assert.Equal(12, b.Preview.Train.Groups + b.Preview.Validation.Groups + b.Preview.Test.Groups);
        Assert.NotEqual(a.Preview.Train.Sha256, b.Preview.Train.Sha256);
    }

    [Fact]
    public void Keeps_requested_partitions_nonempty_without_filling_a_zero_share()
    {
        byte[] skewed = Rows([.. Enumerable.Repeat("dominant", 25), "other", "last"]);
        var triple = GroupedDatasetSplitPlanner.Prepare(skewed, Options(), CancellationToken.None);
        Assert.Equal(25, triple.Preview.Train.Rows);
        Assert.Equal(1, triple.Preview.Validation.Rows);
        Assert.Equal(1, triple.Preview.Test.Rows);
        var pair = GroupedDatasetSplitPlanner.Prepare(skewed, Options(validation: 0), CancellationToken.None);
        Assert.Empty(pair.Validation.Lines);
        Assert.Equal(0, pair.Preview.Validation.Rows);
        Assert.Equal(0, pair.Preview.Validation.Groups);
        Assert.Equal(0, pair.Preview.Validation.Bytes);
        Assert.Throws<InvalidDataException>(() => GroupedDatasetSplitPlanner.Prepare(Rows("a", "b"), Options(), CancellationToken.None));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"Origin\":\"valid\"}")]
    [InlineData("{\"origin\":null}")]
    [InlineData("{\"origin\":42}")]
    [InlineData("{\"origin\":\" \"}")]
    [InlineData("{\"origin\":\" value\"}")]
    [InlineData("{\"origin\":\"\\u0000\"}")]
    [InlineData("{\"origin\":\"\\ud800\"}")]
    [InlineData("{\"origin\":\"private\",\"\\u006frigin\":\"other\"}")]
    [InlineData("{\"origin\":\"private\",\"x\":0,\"x\":1}")]
    [InlineData("{\"origin\":\"private\"}\n\n")]
    [InlineData("{\"origin\":\"private\"}\r")]
    [InlineData("{\"origin\":\"private\"} trailing")]
    public void Refuses_ambiguous_or_incomplete_records_without_echoing_supplied_data(string json)
    {
        var error = Assert.Throws<InvalidDataException>(() => GroupedDatasetSplitPlanner.Prepare(
            Encoding.UTF8.GetBytes(json), Options(), CancellationToken.None));
        Assert.DoesNotContain("private", error.Message);
    }

    [Fact]
    public void Limit_failures_and_cancellation_do_not_silently_accept_a_prefix()
    {
        byte[] oversizedRow = Rows(new string('b', GroupedDatasetSplitPlanner.MaximumLineBytes));
        Assert.Throws<InvalidDataException>(() => GroupedDatasetSplitPlanner.Prepare(oversizedRow, Options(), CancellationToken.None));
        byte[] oversizedCount = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(
            "{\"origin\":\"a\"}\n", GroupedDatasetSplitPlanner.MaximumRows + 1)));
        Assert.Throws<InvalidDataException>(() => GroupedDatasetSplitPlanner.Prepare(oversizedCount, Options(), CancellationToken.None));
        byte[] invalidUtf8 = [(byte)'{', (byte)'"', (byte)'x', (byte)'"', (byte)':', (byte)'"', 0xff, (byte)'"', (byte)'}'];
        Assert.Throws<InvalidDataException>(() => GroupedDatasetSplitPlanner.Prepare(invalidUtf8, Options(), CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => GroupedDatasetSplitPlanner.Prepare(Rows("a"), Options(validation: int.MaxValue), CancellationToken.None));
        Assert.Throws<OperationCanceledException>(() => GroupedDatasetSplitPlanner.Prepare(Rows("a"), Options(), new(true)));
    }
}
