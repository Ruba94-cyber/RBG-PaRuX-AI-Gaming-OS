using System.Security.Cryptography;

namespace PaRuX.Server;

// Prepared-byte writer only. The future Windows managed store must own all
// staging, exact path/handle checks and activation; this type opens no paths.
internal static class GroupedDatasetSplitPublication
{
    // The port must synchronously write one new, private staging member.
    // Its owner can publish the entire directory only after this method returns.
    internal delegate void StageMember(string name, Action<Stream> write);

    internal static void WriteReviewed(GroupedDatasetSplitPlanner.Plan held, string reviewedSha256, StageMember stage, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!held.MatchesReviewedSha256(reviewedSha256)
            || !ReferenceEquals(held.Preview.Train, held.Train.Evidence)
            || !ReferenceEquals(held.Preview.Validation, held.Validation.Evidence)
            || !ReferenceEquals(held.Preview.Test, held.Test.Evidence))
            throw new InvalidDataException("The grouped split no longer matches the exact review. Preview it again.");

        Write("train.jsonl", held.Train);
        Write("validation.jsonl", held.Validation);
        Write("test.jsonl", held.Test);

        void Write(string name, GroupedDatasetSplitPlanner.Partition partition)
        {
            ct.ThrowIfCancellationRequested();
            bool completed = false;
            stage(name, output =>
            {
                if (completed)
                    throw new InvalidDataException("Duplicate managed grouped split member.");
                WriteExactPartition(output, partition, ct);
                completed = true;
            });
            if (!completed)
                throw new InvalidDataException("The managed grouped split did not write a reviewed partition.");
            ct.ThrowIfCancellationRequested();
        }
    }

    private static void WriteExactPartition(Stream output, GroupedDatasetSplitPlanner.Partition partition, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int rows = 0;
        long bytes = 0;
        foreach (ReadOnlyMemory<byte> row in partition.Lines)
        {
            ct.ThrowIfCancellationRequested();
            output.Write(row.Span);
            output.WriteByte((byte)'\n');
            hash.AppendData(row.Span);
            hash.AppendData("\n"u8);
            rows++;
            bytes += row.Length + 1L;
        }

        if (rows != partition.Evidence.Rows || bytes != partition.Evidence.Bytes
            || !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), partition.Evidence.Sha256,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The staged grouped split differs from the reviewed partition.");
        ct.ThrowIfCancellationRequested();
    }
}
