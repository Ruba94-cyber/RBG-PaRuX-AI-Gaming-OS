using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PluginBundleReadOnlySnapshotTests
{
    [Fact]
    public void Read_only_inspection_reports_digest_and_projection_of_the_same_local_zip()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-readonly-plugin-fixture-");
        try
        {
            string zip = Path.Combine(temp.FullName, "synthetic.zip");
            var service = new PluginBundleService(temp.FullName, null!, null!);
            CreateZip(zip, "Fixture A", duplicate: false);
            var first = service.Inspect(zip);
            Assert.True(first.Valid);
            Assert.Equal("Fixture A", first.Manifest.DisplayName);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(zip))), first.BundleSha256);

            CreateZip(zip, "Fixture B", duplicate: false);
            var second = service.Inspect(zip);
            Assert.True(second.Valid);
            Assert.Equal("Fixture B", second.Manifest.DisplayName);
            Assert.NotEqual(first.BundleSha256, second.BundleSha256);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(zip))), second.BundleSha256);
            Assert.Equal(new[] { zip }, Directory.GetFiles(temp.FullName));
            Assert.Empty(Directory.GetDirectories(temp.FullName));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void Ambiguous_duplicate_manifest_is_never_an_inspection_receipt()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-readonly-plugin-duplicate-");
        try
        {
            string zip = Path.Combine(temp.FullName, "synthetic.zip");
            CreateZip(zip, "Fixture A", duplicate: true);
            var result = new PluginBundleService(temp.FullName, null!, null!).Inspect(zip);
            Assert.False(result.Valid);
            Assert.Empty(result.BundleSha256);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void Oversize_zip_is_refused_before_it_can_report_a_digest()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-readonly-plugin-oversize-");
        try
        {
            string zip = Path.Combine(temp.FullName, "synthetic.zip");
            using (var file = File.Create(zip)) file.SetLength(25L * 1024 * 1024);
            var result = new PluginBundleService(temp.FullName, null!, null!).Inspect(zip);
            Assert.False(result.Valid);
            Assert.Empty(result.BundleSha256);
            Assert.Contains("inspection bound", result.Error);
        }
        finally { temp.Delete(recursive: true); }
    }

    private static void CreateZip(string path, string name, bool duplicate)
    {
        using var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        void Manifest(string title)
        {
            using Stream entry = zip.CreateEntry("plugin.json").Open();
            JsonSerializer.Serialize(entry, new PaRuXPluginManifest
            { Id = "fixture-test", DisplayName = title, Publisher = "Synthetic Fixture" });
        }
        Manifest(name);
        if (duplicate) Manifest("Conflicting manifest");
    }
}
