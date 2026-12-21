using System.ComponentModel;
using System.Diagnostics;
using PaRuX.Contracts;

namespace PaRuX.Launcher;

/// <summary>Where the launcher starts the real application from, and with what.</summary>
internal sealed record LaunchPlan(string AppExecutable, string WorkingDirectory, IReadOnlyList<string> Arguments);

/// <summary>
/// The whole launcher behaviour, kept apart from <c>Main</c> so it can be exercised with a stand-in
/// executable. The launcher sits at the package root; the application lives in <c>app\</c>.
/// </summary>
internal static class LauncherCore
{
    internal const string AppFolderName = "app";
    internal const string AppExecutableName = "PaRuX.exe";

    /// <summary>The application executable is missing (damaged or partially extracted package).</summary>
    internal const int ExitAppMissing = 3;
    /// <summary>Windows refused to start the application (blocked by policy, antivirus, access denied...).</summary>
    internal const int ExitStartFailed = 4;

    internal static LaunchPlan Plan(string launcherDirectory, IReadOnlyList<string> arguments)
    {
        string appDirectory = Path.Combine(Path.GetFullPath(launcherDirectory), AppFolderName);
        return new LaunchPlan(Path.Combine(appDirectory, AppExecutableName), appDirectory, arguments);
    }

    internal static string MissingAppMessage(string executable) =>
        "PaRuX cannot start because its application files are missing:\r\n\r\n" + executable +
        "\r\n\r\nExtract the complete ZIP again (keep the \"app\" folder next to PaRuX.exe) and make sure your " +
        "antivirus did not remove files.";

    /// <summary>Starts the application, waits for it and returns its exit code. When the child cannot be
    /// started a message is reported and a non-zero code is returned. <paramref name="useJob"/> ties the
    /// child's life to this process (kill-on-close Job Object).</summary>
    internal static int Run(string launcherDirectory, IReadOnlyList<string> arguments, Action<string> reportError, bool useJob = true) =>
        RunWithPathPreflight(Plan(launcherDirectory, arguments), reportError, plan => Start(plan, reportError, useJob));

    internal static int RunWithPathPreflight(LaunchPlan plan, Action<string> reportError, Func<LaunchPlan, int> start,
        Func<string, FileAttributes>? readAttributes = null)
    {
        readAttributes ??= File.GetAttributes;
        string expectedFile = plan.AppExecutable;
        try
        {
            // Metadata only. Stop before inspecting the child when an
            // ancestor is observed redirected or waiting for a provider.
            DirectoryObservation directory = CorporatePackagePathObservation.InspectDirectoryChain(plan.WorkingDirectory,
                path => ReadLaunchDirectoryAttributes(plan.WorkingDirectory, path, readAttributes));
            if (directory == DirectoryObservation.Unconfirmed)
                return RefuseUnavailablePath(reportError);
            if (directory == DirectoryObservation.Missing)
                throw new DirectoryNotFoundException();

            if (!ConfirmLeaf(plan.AppExecutable))
                return RefuseUnavailablePath(reportError);

            // The installed child in the supported layered Portable layout is
            // the non-single-file Desktop publish, not the bundled root launcher.
            // These fixed adjacent files are prerequisites to entering its .NET host.
            foreach (string leaf in new[] { "PaRuX.dll", "PaRuX.deps.json", "PaRuX.runtimeconfig.json" })
            {
                expectedFile = AppFolderName + @"\" + leaf;
                if (!ConfirmLeaf(Path.Combine(plan.WorkingDirectory, leaf)))
                    return RefuseUnavailablePath(reportError);
            }

            bool ConfirmLeaf(string path)
            {
                FileAttributes attributes = readAttributes(path);
                if ((attributes & CorporatePackagePathObservation.UnavailableLocalPath) != 0)
                    return false;
                if ((attributes & FileAttributes.Directory) != 0)
                    throw new FileNotFoundException();
                return true;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            reportError(MissingAppMessage(expectedFile));
            return ExitAppMissing;
        }
        catch (UnauthorizedAccessException)
        {
            reportError(StartFailureMessage(5));
            return ExitStartFailed;
        }
        catch (IOException)
        {
            reportError(StartFailureMessage(null));
            return ExitStartFailed;
        }

        // Path observation is not an identity lease and cannot guarantee
        // what the OS observes if a path changes after this preflight.
        return start(plan);
    }

    internal static FileAttributes ReadLaunchDirectoryAttributes(string workingDirectory, string observation,
        Func<string, FileAttributes> readAttributes)
    {
        // GetFileAttributesW cannot report attributes for a bare network share.
        // Treat only that exact namespace boundary as structural: this is not
        // evidence of share availability. Every real descendant remains checked.
        return IsUncShareBoundary(workingDirectory, observation)
            ? FileAttributes.Directory : readAttributes(observation);
    }

    private static bool IsUncShareBoundary(string workingDirectory, string observation)
    {
        const string unc = @"\\";
        const string extendedUnc = @"\\?\UNC\";
        int prefix;
        if (workingDirectory.StartsWith(extendedUnc, StringComparison.OrdinalIgnoreCase)) prefix = extendedUnc.Length;
        else if (workingDirectory.StartsWith(unc, StringComparison.Ordinal)) prefix = unc.Length;
        else return false;

        ReadOnlySpan<char> tail = workingDirectory.AsSpan(prefix);
        int serverEnd = tail.IndexOf('\\');
        if (serverEnd <= 0 || !IsUncBoundaryName(tail[..serverEnd])) return false;
        ReadOnlySpan<char> afterServer = tail[(serverEnd + 1)..];
        int shareEnd = afterServer.IndexOf('\\');
        if (shareEnd <= 0 || shareEnd + 1 == afterServer.Length || afterServer[shareEnd + 1] == '\\'
            || !IsUncBoundaryName(afterServer[..shareEnd]))
            return false;
        ReadOnlySpan<char> root = workingDirectory.AsSpan(0, prefix + serverEnd + 1 + shareEnd);
        ReadOnlySpan<char> path = observation.AsSpan();
        return path.Equals(root, StringComparison.OrdinalIgnoreCase)
            || (path.Length == root.Length + 1 && path[^1] == '\\'
                && path[..^1].Equals(root, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsUncBoundaryName(ReadOnlySpan<char> name)
    {
        if (name[^1] is '.' or ' ') return false;
        foreach (char ch in name)
            if (char.IsControl(ch) || ch is '/' or ':' or '<' or '>' or '"' or '|' or '?' or '*')
                return false;
        return true;
    }

    private static int RefuseUnavailablePath(Action<string> reportError)
    {
        reportError("PaRuX could not confirm ordinary application files. An application path is redirected or not available as a local file. " +
            "Use a complete, fully extracted approved Portable ZIP. On a managed PC, ask IT to verify the package location.");
        return ExitStartFailed;
    }

    private static int Start(LaunchPlan plan, Action<string> reportError, bool useJob)
    {
        var info = new ProcessStartInfo(plan.AppExecutable)
        {
            WorkingDirectory = plan.WorkingDirectory,
            UseShellExecute = false,
        };
        foreach (string argument in plan.Arguments) info.ArgumentList.Add(argument);

        using var job = useJob ? KillOnCloseJob.TryCreate() : null;
        Process? started;
        try
        {
            started = Process.Start(info);
        }
        catch (Win32Exception error)
        {
            reportError(StartFailureMessage(error.NativeErrorCode));
            return ExitStartFailed;
        }
        catch (UnauthorizedAccessException)
        {
            reportError(StartFailureMessage(5));
            return ExitStartFailed;
        }
        catch (Exception error) when (error is InvalidOperationException or IOException)
        {
            reportError(StartFailureMessage(null));
            return ExitStartFailed;
        }
        if (started == null)
        {
            reportError(StartFailureMessage(null));
            return ExitStartFailed;
        }

        using Process child = started;
        try
        {
            // A failed assignment (the launcher itself runs inside a restrictive job) must not stop the app.
            job?.TryAssign(child);
            child.WaitForExit();
            return child.ExitCode;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException)
        {
            reportError("PaRuX was started, but the launcher could not confirm how it ended. " +
                "Check whether PaRuX is already running before trying again.");
            return ExitStartFailed;
        }
    }

    // Classify only documented native start codes. Do not copy exception messages
    // (they can contain local paths) or suggest elevation/bypassing managed controls.
    internal static string StartFailureMessage(int? code)
    {
        string recovery = code switch
        {
            5 => "Access was denied. Check that your account can read and run files in the extracted folder. " +
                "On a managed PC, ask IT to check file permissions and application policy.",
            740 => "Windows requires elevation for the application it found. PaRuX Portable does not request it. " +
                "Ask IT to verify the approved Portable package and its launch policy.",
            577 or 1260 => "Windows rejected the application because of signature or application-control policy. " +
                "Ask IT to verify the approved package and policy.",
            2 or 3 => "A required application path was not available at launch. Check the complete ZIP was extracted " +
                "and the app folder is still beside the launcher.",
            126 or 193 or 216 => "The application or a required component was missing, invalid, or incompatible. " +
                "Check that the complete Windows x64 Portable ZIP matches this PC.",
            _ => "Check that the complete ZIP is extracted and the folder remains accessible. " +
                "On a managed PC, report the error to IT before retrying.",
        };
        return "Windows could not start PaRuX." +
            (code is int native ? " (Windows error " + native.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")" : "") +
            "\r\n\r\n" + recovery;
    }
}
