using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Server;

if (!NativeWindowsAmd64.IsSupported())
{
    Console.Error.WriteLine("BLOCKED: a native Windows x64 process is required. No inputs were read.");
    return 2;
}

if (args.Length != 4)
{
    Console.Error.WriteLine("Usage: <ComfyUI directory> <existing input image basename> <validation id> <new output JSON path>");
    return 2;
}

var files = new List<FileStream>();
string? temporary = null;
bool ownsTemporary = false;
try
{
    var request = Wan14BImageValidationGraph.Prepare(args[2], args[1],
        "A blue ceramic mug on a white table, camera slowly moves to the right.", 640, 352, 17, 7);
    string root = OrdinaryLocalPath(args[0], directory: true);
    string rootInput = Path.Combine(root, "input");
    string input = OrdinaryLocalPath(Path.Combine(rootInput, args[1]), directory: false);
    FileStream startImage = OpenLeased(input);
    files.Add(startImage);
    if (startImage.Length is < 16 or > 16 * 1024 * 1024 || !HasSupportedImageHeader(startImage, Path.GetExtension(input)))
        throw new InvalidDataException("A bounded supported start-image header is required.");

    string output = Path.GetFullPath(args[3]);
    if (!Path.IsPathFullyQualified(args[3]) || !string.Equals(Path.GetExtension(output), ".json", StringComparison.OrdinalIgnoreCase)
        || Path.GetFileName(output).Length > 120 || Path.GetFileName(output).Contains(':'))
        throw new InvalidDataException("A new ordinary JSON output file is required.");
    string parent = OrdinaryLocalPath(Path.GetDirectoryName(output)!, directory: true);
    if (File.Exists(output) || Directory.Exists(output))
        throw new IOException("The validation output already exists.");

    foreach (var asset in Wan14BImageValidationGraph.ExpectedAssets)
    {
        string assetPath = OrdinaryLocalPath(Path.Combine(root, "models", asset.Folder, asset.File), directory: false);
        FileStream stream = OpenLeased(assetPath);
        files.Add(stream);
        if (stream.Length != asset.Bytes || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(stream)),
            asset.Sha256, StringComparison.Ordinal))
            throw new InvalidDataException("An installed model asset did not match its exact published length and SHA-256.");
    }

    temporary = Path.Combine(parent, ".parux-i2v-validation-" + Guid.NewGuid().ToString("N") + ".json");
    using (var result = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    {
        ownsTemporary = true;
        JsonSerializer.Serialize(result, request, new JsonSerializerOptions { WriteIndented = true });
        result.Flush(flushToDisk: true);
    }
    File.Move(temporary, output, overwrite: false);
    temporary = null;
    Console.WriteLine("PASS: verified inputs and generated a bounded validation graph. No render was started.");
    return 0;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
{
    // Do not echo paths or arbitrary exception content into a release-validation report.
    Console.Error.WriteLine("BLOCKED: the validation graph was not written. Check the exact local asset pins, input image and new output path.");
    return 2;
}
finally
{
    foreach (FileStream stream in files) stream.Dispose();
    if (ownsTemporary && temporary != null)
    {
        try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

static FileStream OpenLeased(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
    1024 * 1024, FileOptions.SequentialScan);

static string OrdinaryLocalPath(string raw, bool directory)
{
    string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
    if (!Path.IsPathFullyQualified(raw) || path.Length < 3 || !char.IsAsciiLetter(path[0]) ||
        path[1] != ':' || path[2] != Path.DirectorySeparatorChar || path.AsSpan(2).Contains(':') ||
        new DriveInfo(Path.GetPathRoot(path)!).DriveType is not (DriveType.Fixed or DriveType.Removable))
        throw new InvalidDataException("An ordinary fully qualified local drive path is required.");
    for (string? part = path; part is not null; part = Path.GetDirectoryName(part))
    {
        FileAttributes flags = File.GetAttributes(part);
        bool requireDirectory = part != path || directory;
        if ((flags & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            ((flags & FileAttributes.Directory) != 0) != requireDirectory)
            throw new InvalidDataException("Redirected or unexpected files are not admitted.");
    }
    return path;
}

static bool HasSupportedImageHeader(Stream input, string ext)
{
    Span<byte> header = stackalloc byte[16];
    input.ReadExactly(header);
    return ext switch
    {
        ".png" => header[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
        ".jpg" or ".jpeg" => header[0] == 255 && header[1] == 216 && header[2] == 255,
        ".webp" => header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8),
        _ => false
    };
}


internal static class NativeWindowsAmd64
{
    internal static bool IsSupported()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) return false;
        try
        {
            return IsWow64Process2(GetCurrentProcess(), out ushort process, out ushort machine)
                && process == 0 && machine == 0x8664;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWow64Process2(IntPtr handle, out ushort processMachine, out ushort nativeMachine);
}
