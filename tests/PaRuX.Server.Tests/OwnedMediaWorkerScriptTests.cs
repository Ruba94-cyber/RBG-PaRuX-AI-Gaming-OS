using System.Text;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OwnedMediaWorkerScriptTests
{
    [Fact]
    public void Reusing_complete_source_does_not_rewrite_it_and_repair_publishes_all_bytes()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("media-script-fixture-");
        try
        {
            string target = Path.Combine(directory.FullName, "worker.py");
            const string first = "print('fixture più')\n";
            OwnedMediaWorkerScript.Ensure(target, first, default);
            File.SetLastWriteTimeUtc(target, DateTime.UnixEpoch.AddDays(40));
            DateTime stamp = File.GetLastWriteTimeUtc(target);
            OwnedMediaWorkerScript.Ensure(target, first, default);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(target));

            const string second = "print('repaired fixture')\n";
            OwnedMediaWorkerScript.Ensure(target, second, default);
            Assert.Equal(Encoding.UTF8.GetBytes(second), File.ReadAllBytes(target));
            Assert.Empty(directory.GetFiles("*.tmp"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void A_cancelled_publish_keeps_the_existing_script_and_does_not_stage()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cancelled-media-script-fixture-");
        try
        {
            string target = Path.Combine(directory.FullName, "worker.py");
            File.WriteAllText(target, "previous complete script");
            Assert.Throws<OperationCanceledException>(() =>
                OwnedMediaWorkerScript.Ensure(target, "new script", new CancellationToken(canceled: true)));
            Assert.Equal("previous complete script", File.ReadAllText(target));
            Assert.Empty(directory.GetFiles("*.tmp"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [LinuxOwnedMediaFact]
    public void A_linked_script_refuses_without_reading_or_replacing_its_target()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("linked-media-script-fixture-");
        try
        {
            string original = Path.Combine(directory.FullName, "original.py");
            string link = Path.Combine(directory.FullName, "worker.py");
            File.WriteAllText(original, "untouched");
            File.CreateSymbolicLink(link, original);
            Assert.Throws<InvalidDataException>(() => OwnedMediaWorkerScript.Ensure(link, "changed", default));
            Assert.Equal("untouched", File.ReadAllText(original));
            Assert.NotNull(new FileInfo(link).LinkTarget);
            File.Delete(original);
            Assert.Throws<InvalidDataException>(() => OwnedMediaWorkerScript.Ensure(link, "changed", default));
            Assert.NotNull(new FileInfo(link).LinkTarget);
        }
        finally { directory.Delete(recursive: true); }
    }

    [LinuxOwnedMediaFact]
    public async Task Readers_only_observe_complete_scripts_while_one_is_replaced()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("concurrent-media-script-fixture-");
        try
        {
            string target = Path.Combine(directory.FullName, "worker.py");
            string left = new string('a', 8192);
            string right = new string('b', 8192);
            OwnedMediaWorkerScript.Ensure(target, left, default);
            var warmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task writer = Task.Run(async () =>
            {
                await warmed.Task.WaitAsync(timeout.Token);
                for (int i = 0; i < 30; i++)
                {
                    OwnedMediaWorkerScript.Ensure(target, (i & 1) == 0 ? right : left, timeout.Token);
                    await Task.Yield();
                }
            });
            try
            {
                for (int i = 0; i < 80; i++)
                {
                    using var file = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    using var reader = new StreamReader(file);
                    warmed.TrySetResult();
                    string observed = await reader.ReadToEndAsync(timeout.Token);
                    Assert.True(observed == left || observed == right);
                    await Task.Yield();
                }
            }
            finally { await writer; }
            Assert.Empty(directory.GetFiles("*.tmp"));
        }
        finally { directory.Delete(recursive: true); }
    }
}
