using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Server;

if (!NativeWindowsAmd64.IsSupported())
{
    Console.Error.WriteLine("BLOCKED: a native Windows x64 process is required. No inputs were read.");
    return 2;
}

string? mode = args.Length == 0 ? null : args[0];
bool speechInputsOnly = mode is "--speech-inputs" or "--verify-speech-inputs";
bool verifySpeechPackage = mode == "--verify-speech-package";
bool verifySpeech = verifySpeechPackage || mode is "--verify-speech" or "--verify-speech-inputs";
bool verifyImagePackage = mode == "--verify-image-package";
bool verifyImageProfile = verifyImagePackage || mode == "--verify-image-profile";
bool customImage = verifyImageProfile || mode == "--image-profile";
bool speech = verifySpeech || mode is "--speech" or "--speech-inputs";
if (args.Length != (verifyImageProfile ? 9 : verifySpeech ? 7 : speech ? 6 : customImage ? 8 : 4))
{
    Console.Error.WriteLine("Usage: <ComfyUI directory> <existing input image basename> <validation id> <new output JSON path>");
    Console.Error.WriteLine("  or: --speech <ComfyUI directory> <existing input image basename> <existing input WAV basename> <validation id> <new output JSON path>");
    Console.Error.WriteLine("  or: --verify-speech <ComfyUI directory> <start image basename> <input WAV basename> <validation id> <existing graph JSON> <saved receipt JSON>");
    Console.Error.WriteLine("  or: --verify-speech-package <ComfyUI directory> <start image basename> <input WAV basename> <validation id> <existing graph JSON> <saved full-preparation input receipt JSON>");
    Console.Error.WriteLine("  or: --image-profile <ComfyUI directory> <start image basename> <validation id> <new output JSON path> <width> <height> <frames>");
    Console.Error.WriteLine("  or: --verify-image-profile <ComfyUI directory> <start image basename> <validation id> <existing graph JSON> <saved receipt JSON> <width> <height> <frames>");
    Console.Error.WriteLine("  or: --verify-image-package <ComfyUI directory> <start image basename> <validation id> <existing graph JSON> <saved v2 receipt JSON> <width> <height> <frames>");
    Console.Error.WriteLine("       Explicit opt-in; reads up to 35,579,207,879 bytes of existing model assets. No renderer is started.");
    Console.Error.WriteLine("  or: use --speech-inputs / --verify-speech-inputs for input-only preparation / review (no model asset approval).");
    return 2;
}

string imageName = args[speech || customImage ? 2 : 1];
string outputPath = args[speech ? 5 : customImage ? 4 : 3];

var files = new List<FileStream>();
string? temporary = null;
bool ownsTemporary = false;
try
{
    int firstDimension = verifyImageProfile ? 6 : 5;
    var profile = customImage
        ? Wan14BImageValidationGraph.ValidationProfile.Parse(args[firstDimension], args[firstDimension + 1], args[firstDimension + 2])
        : new Wan14BImageValidationGraph.ValidationProfile(640, 352, 17);
    var request = speech
        ? Wan14BSpeechValidationGraph.PrepareValidationRun(args[4], imageName, args[3])
        : profile.PrepareGraph(args[customImage ? 3 : 2], imageName);
    string root = OrdinaryLocalPath(args[speech || customImage ? 1 : 0], directory: true);
    string rootInput = Path.Combine(root, "input");
    string input = OrdinaryLocalPath(Path.Combine(rootInput, imageName), directory: false);
    FileStream OpenInput(string path) => verifySpeechPackage || verifyImagePackage
        ? WindowsPackageRead.OpenExact(path) : OpenLeased(path);
    FileStream startImage = OpenInput(input);
    files.Add(startImage);
    Wan14BSpeechValidationGraph.ObservedInputs? speechInputs = null;
    if (speech)
    {
        string audio = OrdinaryLocalPath(Path.Combine(rootInput, args[3]), directory: false);
        FileStream wav = OpenInput(audio);
        files.Add(wav);
        speechInputs = Wan14BSpeechValidationGraph.ObserveInputs(startImage, Path.GetExtension(input), wav);
    }
    if (verifyImageProfile)
    {
        FileStream graph = OpenInput(OrdinaryLocalPath(outputPath, directory: false));
        files.Add(graph);
        FileStream receipt = OpenInput(OrdinaryLocalPath(args[5], directory: false));
        files.Add(receipt);
        if (verifyImagePackage)
        {
            string report = profile.VerifyStagedPackage(args[3], imageName, startImage, graph, receipt,
                asset => OpenInput(OrdinaryLocalPath(
                    Path.Combine(root, "models", asset.Folder, asset.File), directory: false)));
            Console.WriteLine(report);
            return 0;
        }
        profile.VerifyReceipt(args[3], imageName, startImage, graph, receipt);
        Console.WriteLine("PASS: exact image profile receipt, graph and staged image match. No model assets or rendering were checked.");
        return 0;
    }

    var graphOptions = new JsonSerializerOptions { WriteIndented = true };
    byte[]? exactGraph = (!verifySpeech && speechInputs is not null) || customImage
        ? JsonSerializer.SerializeToUtf8Bytes(request, graphOptions) : null;
    string? imageReceipt = null;
    if (customImage)
        imageReceipt = profile.MakeReceipt(startImage, Path.GetExtension(input), exactGraph!);
    else if (!speech && (startImage.Length is < 16 or > 16 * 1024 * 1024 ||
        !HasSupportedImageHeader(startImage, Path.GetExtension(input))))
        throw new InvalidDataException("A bounded supported start-image header is required.");

    if (verifySpeech)
    {
        FileStream graph = OpenInput(OrdinaryLocalPath(outputPath, directory: false));
        files.Add(graph);
        FileStream receipt = OpenInput(OrdinaryLocalPath(args[6], directory: false));
        files.Add(receipt);
        if (verifySpeechPackage)
        {
            // Path-free report only. The existing graph and media remain open
            // while all four fixed publisher file handles are checked together.
            string report = Wan14BSpeechValidationGraph.VerifyStagedPackage(speechInputs!, args[4], imageName, args[3],
                graph, receipt, asset => OpenInput(OrdinaryLocalPath(
                    Path.Combine(root, "models", asset.Folder, asset.File), directory: false)));
            Console.WriteLine(report);
            return 0;
        }
        Wan14BSpeechValidationGraph.VerifyInputReceipt(speechInputs!, args[4], imageName, args[3], graph, receipt, inputsOnly: speechInputsOnly);
        Console.WriteLine(speechInputsOnly
            ? "PASS: exact input-only receipt and graph match. No model assets or rendering were checked."
            : "PASS: saved receipt matches the exact validation graph and staged image and speech bytes. No render was started.");
        return 0;
    }

    string output = Path.GetFullPath(outputPath);
    if (!Path.IsPathFullyQualified(outputPath) || !string.Equals(Path.GetExtension(output), ".json", StringComparison.OrdinalIgnoreCase)
        || Path.GetFileName(output).Length > 120 || Path.GetFileName(output).Contains(':'))
        throw new InvalidDataException("A new ordinary JSON output file is required.");
    string parent = OrdinaryLocalPath(Path.GetDirectoryName(output)!, directory: true);
    if (File.Exists(output) || Directory.Exists(output))
        throw new IOException("The validation output already exists.");

    // The alternate profile is input/graph preflight only; it is useful before
    // acquiring any model assets and supplies no asset-admission evidence.
    if (!customImage && !speechInputsOnly)
    {
        var expectedAssets = speech ? Wan14BSpeechValidationGraph.ExpectedAssets : Wan14BImageValidationGraph.ExpectedAssets;
        foreach (var asset in expectedAssets)
        {
            string assetPath = OrdinaryLocalPath(Path.Combine(root, "models", asset.Folder, asset.File), directory: false);
            FileStream stream = OpenLeased(assetPath);
            files.Add(stream);
            if (stream.Length != asset.Bytes || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(stream)),
                asset.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException("An installed model asset did not match its exact published length and SHA-256.");
        }
    }

    string? inputReceipt = speechInputs is null
        ? imageReceipt : Wan14BSpeechValidationGraph.InputReceipt(speechInputs, exactGraph!, inputsOnly: speechInputsOnly);

    temporary = Path.Combine(parent, (speech ? ".parux-s2v-validation-" : ".parux-i2v-validation-")
        + Guid.NewGuid().ToString("N") + ".json");
    using (var result = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    {
        ownsTemporary = true;
        if (exactGraph is null) JsonSerializer.Serialize(result, request, graphOptions);
        else result.Write(exactGraph);
        result.Flush(flushToDisk: true);
    }
    File.Move(temporary, output, overwrite: false);
    temporary = null;
    Console.WriteLine(customImage
        ? "PASS: prepared a bounded image profile. Model assets and native execution were not checked."
        : speechInputsOnly
            ? "PASS: prepared exact sound-to-video inputs and graph only. Model assets and native execution were not checked."
            : "PASS: verified inputs and generated a bounded validation graph. No render was started.");
    if (inputReceipt is not null) Console.WriteLine(inputReceipt);
    return 0;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
{
    // Do not echo paths or arbitrary exception content into a release-validation report.
    Console.Error.WriteLine(verifyImagePackage
        ? "BLOCKED: the exact staged image graph, v2 receipt or pinned model package could not be rechecked. No renderer was started."
        : verifyImageProfile
        ? "BLOCKED: the saved image profile receipt did not match the exact local graph and image."
        : verifySpeechPackage
        ? "BLOCKED: the exact staged graph, inputs or pinned model package could not be rechecked. No renderer was started."
        : verifySpeech
        ? "BLOCKED: the saved receipt could not be verified against the exact local graph and media inputs."
        : speechInputsOnly
            ? "BLOCKED: the input-only speech graph was not written. Check both local inputs and the new output path."
        : customImage
            ? "BLOCKED: the image profile was not written. Check dimensions, the local image and the new output path."
            : "BLOCKED: the validation graph was not written. Check exact local asset pins, media inputs and the new output path.");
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
    return Wan14BImageValidationGraph.HasSupportedImageHeader(header, ext);
}


// The new package check refuses redirected/deferred files on the held
// handle. Older input/graph-only modes use their existing read behavior.
internal static class WindowsPackageRead
{
    internal static FileStream OpenExact(string path)
    {
        const uint genericRead = 0x80000000, shareRead = 1, openExisting = 3;
        const uint openReparsePoint = 0x00200000, openNoRecall = 0x00100000, sequentialScan = 0x08000000;
        SafeFileHandle handle = CreateFileW(path, genericRead, shareRead, IntPtr.Zero, openExisting,
            openReparsePoint | openNoRecall | sequentialScan, IntPtr.Zero);
        try
        {
            const uint unavailable = (uint)(FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Directory
                | FileAttributes.Device) | 0x00040000 | 0x00400000; // Recall-on-open / recall-on-data-access.
            var final = new StringBuilder(32_768);
            if (handle.IsInvalid || GetFileType(handle) != 1
                || !GetFileInformationByHandleEx(handle, 9 /* FileAttributeTagInfo */, out var attributes, 8)
                || (attributes.Attributes & unavailable) != 0)
                throw Invalid();
            uint count = GetFinalPathNameByHandleW(handle, final, (uint)final.Capacity, 0);
            string observed = final.ToString();
            if (count == 0 || count >= final.Capacity || count != observed.Length
                || !observed.StartsWith(@"\\?\", StringComparison.Ordinal)
                || !string.Equals(observed[4..], path, StringComparison.OrdinalIgnoreCase))
                throw Invalid();
            var stream = new FileStream(handle, FileAccess.Read, 1024 * 1024, isAsync: false);
            handle = null!; // The stream now owns the exact opened file.
            return stream;
        }
        finally { handle?.Dispose(); }

        static IOException Invalid() => new("A local package file did not resolve to its exact held identity.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        public uint Attributes;
        public uint Tag;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetFileType(SafeFileHandle file);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileAttributeTagInfo info, uint bytes);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder name, uint size, uint flags);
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
