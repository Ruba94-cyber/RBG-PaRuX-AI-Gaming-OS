using System;
using System.IO;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal enum CorporatePortableCoreFiles { NotApplicable, Present, Incomplete, Unconfirmed }

/// <summary>Checks only the Corporate layered self-contained Core's fixed prerequisites.
/// A metadata preflight is not a directory/handle lease or a launch success.</summary>
internal static class CorporatePortableCoreStartup
{
    internal const string ChildFolder = "PaRuX.Server";
    internal const string ChildExecutable = "PaRuX.Server.exe";

    internal static CorporatePortableCoreFiles Observe(string appDirectory, string executable,
        Func<string, FileAttributes>? readAttributes = null)
    {
        readAttributes ??= File.GetAttributes;
        string app = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDirectory));
        string child = Path.Combine(app, ChildFolder);
        if (!string.Equals(Path.GetFileName(app), PaRuXDataRoot.PackageAppFolderName, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetFullPath(executable), Path.Combine(child, ChildExecutable), StringComparison.OrdinalIgnoreCase))
            return CorporatePortableCoreFiles.NotApplicable;

        string marker = Path.Combine(app, CorporateMode.MarkerFileName);
        // Do not infer this edition from the executable name or inherited
        // environment alone. Never inspect a marker via a redirected ancestor.
        if (DirectoryAt(app) != DirectoryObservation.Ordinary || LeafAt(marker) != DirectoryObservation.Ordinary)
            return CorporatePortableCoreFiles.NotApplicable;

        DirectoryObservation childDirectory = DirectoryAt(child);
        if (childDirectory != DirectoryObservation.Ordinary) return ToOutcome(childDirectory);

        foreach (string leaf in new[]
        {
            ChildExecutable, "PaRuX.Server.dll", "PaRuX.Server.deps.json", "PaRuX.Server.runtimeconfig.json",
            "hostfxr.dll", "hostpolicy.dll", "coreclr.dll", "System.Private.CoreLib.dll"
        })
        {
            DirectoryObservation observed = LeafAt(Path.Combine(child, leaf));
            if (observed != DirectoryObservation.Ordinary) return ToOutcome(observed);
        }

        // If the marker or directory state changes after observing members, do
        // not dispatch based on the earlier positive package observation.
        return DirectoryAt(child) == DirectoryObservation.Ordinary && LeafAt(marker) == DirectoryObservation.Ordinary
            ? CorporatePortableCoreFiles.Present : CorporatePortableCoreFiles.Unconfirmed;

        DirectoryObservation DirectoryAt(string path)
        {
            try { return CorporatePackagePathObservation.InspectDirectoryChain(path, readAttributes); }
            catch (Exception ex) when (Unavailable(ex)) { return DirectoryObservation.Unconfirmed; }
        }

        DirectoryObservation LeafAt(string path)
        {
            try
            {
                FileAttributes attributes = readAttributes(path);
                if ((attributes & CorporatePackagePathObservation.UnavailableLocalPath) != 0)
                    return DirectoryObservation.Unconfirmed;
                return (attributes & FileAttributes.Directory) == 0 ? DirectoryObservation.Ordinary : DirectoryObservation.Missing;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            { return DirectoryObservation.Missing; }
            catch (Exception ex) when (Unavailable(ex)) { return DirectoryObservation.Unconfirmed; }
        }

        static CorporatePortableCoreFiles ToOutcome(DirectoryObservation observed) => observed == DirectoryObservation.Missing
            ? CorporatePortableCoreFiles.Incomplete : CorporatePortableCoreFiles.Unconfirmed;
    }

    private static bool Unavailable(Exception error) => error is IOException or UnauthorizedAccessException
        or System.Security.SecurityException or NotSupportedException or ArgumentException;
}
