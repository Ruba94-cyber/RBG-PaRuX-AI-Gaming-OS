using System.Buffers.Binary;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

var steps = new List<string>();
int Finish(string status, string detail, int code)
{
    Console.WriteLine(JsonSerializer.Serialize(new { scope = "windows-emulator-save-publish-disposable-fixture",
        status, detail, steps, os = System.Runtime.InteropServices.RuntimeInformation.OSDescription }));
    return code;
}

if (args.Length != 1 || args[0] is not ("--run-disposable-fixture" or "--check-managed-layout"))
    return Finish("NOT RUN", "Use one supported option; no paths accepted.", 2);
try
{
    CheckManagedLayout();
    steps.Add("Managed rename layout and literal leaf guards checked.");
    if (args[0] == "--check-managed-layout")
        return Finish("NOT RUN", "Managed layout checks passed; no native calls were made.", 2);
    if (!OperatingSystem.IsWindows())
        return Finish("NOT RUN", "Native Windows required; no fixture files created.", 2);

    string temp = Path.GetFullPath(Path.GetTempPath());
    string? drive = Path.GetPathRoot(temp);
    if (drive is not { Length: 3 } || new DriveInfo(drive).DriveType != DriveType.Fixed ||
        new DriveInfo(drive).DriveFormat != "NTFS" || !PlainAncestry(temp))
        return Finish("NOT RUN", "Plain local fixed NTFS temp required; no fixture files created.", 2);
    Execute(steps);
    return Finish("PASS", "Only the disposable single-file primitive was verified.", 0);
}
catch (Win32Exception error)
{
    return Finish("FAIL", $"Win32 error {error.NativeErrorCode}", 1);
}
catch (InvalidOperationException error)
{
    return Finish("FAIL", error.Message, 1);
}
catch (Exception error)
{
    return Finish("FAIL", error.GetType().Name, 1);
}

static void Execute(List<string> steps)
{
    string root = Directory.CreateTempSubdirectory("parux-save-publish-fixture-").FullName;
    string saves = Path.Combine(root, "saves");
    string staging = Path.Combine(root, "staging");
    var owned = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
    var dirs = new List<string> { root };
    void Create(string path, byte[] bytes)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(bytes);
        output.Flush(flushToDisk: true);
        owned.Add(path, bytes);
    }

    try
    {
        Check(PlainAncestry(root), "New fixture root inherited unexpected path state.");
        using var rootPin = WindowsCreateOnlyPublish.Open(root, directory: true);
        Directory.CreateDirectory(saves);
        dirs.Add(saves);
        Directory.CreateDirectory(staging);
        dirs.Add(staging);
        using var savePin = WindowsCreateOnlyPublish.Open(saves, directory: true);
        using var stagePin = WindowsCreateOnlyPublish.Open(staging, directory: true);
        _ = WindowsCreateOnlyPublish.Identity(rootPin, directory: true);
        _ = WindowsCreateOnlyPublish.Identity(stagePin, directory: true);

        byte[] reviewed = "reviewed save bytes"u8.ToArray();
        byte[] occupied = "retained original"u8.ToArray();
        byte[] unrelated = "unrelated untouched file"u8.ToArray();
        byte[] digest = SHA256.HashData(reviewed);
        string retained = Path.Combine(saves, "save-occupied");
        string sibling = Path.Combine(saves, "unrelated-fixture");
        string successSource = Path.Combine(staging, "new-stage");
        string collisionSource = Path.Combine(staging, "collision-stage");
        string target = Path.Combine(saves, "save-new");
        string cancelled = Path.Combine(saves, "save-cancelled");
        Create(retained, occupied);
        Create(sibling, unrelated);
        Create(successSource, reviewed);
        Create(collisionSource, reviewed);

        using (var file = WindowsCreateOnlyPublish.Open(collisionSource, directory: false))
        {
            var wrongDigest = SHA256.HashData(unrelated);
            try
            {
                WindowsCreateOnlyPublish.Publish(file, savePin, "save-cancelled", wrongDigest, CancellationToken.None);
                throw new InvalidOperationException("Unreviewed bytes unexpectedly published.");
            }
            catch (IOException) { }
            RequireAbsent(cancelled);
            try
            {
                WindowsCreateOnlyPublish.Publish(file, savePin, "save-cancelled", digest, new CancellationToken(true));
                throw new InvalidOperationException("Cancelled request unexpectedly published.");
            }
            catch (OperationCanceledException) { }
            RequireAbsent(cancelled);
            Check(WindowsCreateOnlyPublish.Digest(file).SequenceEqual(digest), "Refused attempt changed staging.");
            steps.Add("Digest mismatch and cancellation before commit left the destination absent.");

            try
            {
                WindowsCreateOnlyPublish.Publish(file, savePin, "save-occupied", digest, CancellationToken.None);
                throw new InvalidOperationException("An occupied target unexpectedly accepted publication.");
            }
            catch (Win32Exception error) when (error.NativeErrorCode is 80 or 183) { }
            Check(WindowsCreateOnlyPublish.Digest(file).SequenceEqual(digest), "Occupied target changed staging.");
        }
        Check(File.ReadAllBytes(collisionSource).SequenceEqual(reviewed) &&
              File.ReadAllBytes(retained).SequenceEqual(occupied), "Occupied target or original staging bytes changed.");
        steps.Add("Occupied leaf was rejected without replacing existing bytes or moving its staging file.");

        RequireAbsent(target);
        WindowsCreateOnlyPublish.FileIdentity originalId;
        using (var file = WindowsCreateOnlyPublish.Open(successSource, directory: false))
        {
            originalId = WindowsCreateOnlyPublish.Identity(file, directory: false);
            WindowsCreateOnlyPublish.Publish(file, savePin, "save-new", digest, CancellationToken.None);
            owned.Add(target, reviewed);
        }
        RequireAbsent(successSource);
        using (var observed = WindowsCreateOnlyPublish.Open(target, directory: false))
            Check(WindowsCreateOnlyPublish.Identity(observed, directory: false) == originalId &&
                  WindowsCreateOnlyPublish.Digest(observed).SequenceEqual(digest), "New leaf is not the exact reviewed staging file.");
        Check(File.ReadAllBytes(sibling).SequenceEqual(unrelated) &&
              File.ReadAllBytes(retained).SequenceEqual(occupied), "Publication changed unrelated or previously occupied bytes.");
        steps.Add("Absent leaf now holds the same staged file identity and reviewed bytes; unrelated bytes are unchanged.");
    }
    finally
    {
        // Only the random fixture tree and its own expected ordinary bytes.
        // No recursive deletion or cleanup of a changed/unexpected file.
        foreach (var pair in owned)
        {
            string path = pair.Key;
            Check(PlainAncestry(Path.GetDirectoryName(path)!), "Fixture cleanup found changed ancestry.");
            using var rootPin = WindowsCreateOnlyPublish.Open(root, directory: true);
            using var parentPin = WindowsCreateOnlyPublish.Open(Path.GetDirectoryName(path)!, directory: true);
            try
            {
                using var file = WindowsCreateOnlyPublish.Open(path, directory: false);
                WindowsCreateOnlyPublish.RemoveOwnFixture(file, pair.Value);
            }
            catch (Win32Exception error) when (error.NativeErrorCode == 2) { }
        }
        foreach (string directory in dirs.AsEnumerable().Reverse())
        {
            Check(PlainAncestry(directory), "Fixture cleanup found a changed directory.");
            Directory.Delete(directory, recursive: false);
        }
    }
}

static void RequireAbsent(string file)
{
    try
    {
        _ = File.GetAttributes(file);
        throw new InvalidOperationException("A fixture name expected absent was occupied.");
    }
    catch (FileNotFoundException) { }
}

static bool PlainAncestry(string path)
{
    for (DirectoryInfo? current = new(path); current is not null; current = current.Parent)
        if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0) return false;
    return true;
}

static void CheckManagedLayout()
{
    foreach (string invalid in new[] { "save-", "save-../name", "save-name:stream", "C:\\thing", "save-A", "save-a " })
        Check(!WindowsCreateOnlyPublish.AllowedLeaf(invalid), "Noncanonical fixture leaf was admitted.");
    const string Leaf = "save-new";
    var buffer = WindowsCreateOnlyPublish.BuildRenameBuffer((IntPtr)17, Leaf);
    int root = IntPtr.Size, length = root * 2, name = length + 4;
    Check(BinaryPrimitives.ReadUInt32LittleEndian(buffer) == 0 &&
        (IntPtr.Size == 8 ? BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(root)) :
        BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(root))) == 17 &&
        BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(length)) == Leaf.Length * 2 &&
        Encoding.Unicode.GetString(buffer, name, Leaf.Length * 2) == Leaf &&
        BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(name + Leaf.Length * 2)) == 0,
        "Managed rename buffer is not a zero-replace, held-parent, one-leaf request.");
}

static void Check(bool passed, string detail)
{
    if (!passed) throw new InvalidOperationException(detail);
}
