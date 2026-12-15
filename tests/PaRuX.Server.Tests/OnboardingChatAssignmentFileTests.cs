using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OnboardingChatAssignmentFileTests
{
    [Theory]
    [InlineData("single", true)]
    [InlineData("split-first-shard", true)]
    [InlineData("changed-time", false)]
    [InlineData("split-changed-time", false)]
    [InlineData("single-changed-size", false)]
    [InlineData("split-incompatible-total", false)]
    [InlineData("unknown-time", false)]
    [InlineData("non-utc-time", false)]
    [InlineData("bad-header", false)]
    [InlineData("deleted", false)]
    public void Applies_only_the_reviewed_entry_shard_observation(string scenario, bool accepts)
    {
        string path = Path.GetTempFileName();
        try
        {
            var bytes = new byte[65536];
            "GGUF"u8.CopyTo(bytes);
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch.AddDays(12345));
            DateTime time = File.GetLastWriteTimeUtc(path);
            bool split = scenario.StartsWith("split-", StringComparison.Ordinal);
            long size = split && scenario != "split-incompatible-total" ? bytes.Length * 2 : bytes.Length;
            switch (scenario)
            {
                case "changed-time":
                case "split-changed-time": File.SetLastWriteTimeUtc(path, time.AddSeconds(5)); break;
                case "single-changed-size":
                    using (FileStream write = File.OpenWrite(path)) write.SetLength(size + 4);
                    File.SetLastWriteTimeUtc(path, time); break;
                case "unknown-time": time = default; break;
                case "non-utc-time": time = DateTime.SpecifyKind(time, DateTimeKind.Unspecified); break;
                case "bad-header": bytes[0] = (byte)'X'; File.WriteAllBytes(path, bytes);
                    File.SetLastWriteTimeUtc(path, time); break;
                case "deleted": File.Delete(path); break;
            }

            using FileStream? lease = new OnboardingChatAssignmentFile(path, size, time, split).TryOpen();
            Assert.Equal(accepts, lease is not null);
            if (lease is not null)
            {
                Assert.True(lease.CanRead);
                Assert.False(lease.CanWrite);
                Assert.Equal(File.GetLastWriteTimeUtc(path), File.GetLastWriteTimeUtc(lease.SafeFileHandle));
            }
        }
        finally { File.Delete(path); }
    }
}
