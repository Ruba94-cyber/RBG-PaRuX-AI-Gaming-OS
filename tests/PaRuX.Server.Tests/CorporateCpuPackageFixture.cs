namespace PaRuX.Server.Tests;

internal static class CorporateCpuPackageFixture
{
    // Ordinary disposable metadata fixture; these bytes are neither DLLs nor executable.
    internal static void WriteAppLocalDependencies(string directory)
    {
        foreach (string file in new[] { "vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll", "msvcp140_1.dll" })
            File.WriteAllBytes(Path.Combine(directory, file), new byte[] { 1, 2, 3 });
    }
}
