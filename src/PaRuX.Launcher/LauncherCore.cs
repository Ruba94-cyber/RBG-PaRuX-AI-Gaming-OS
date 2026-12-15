using System.ComponentModel;
using System.Diagnostics;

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
    internal static int Run(string launcherDirectory, IReadOnlyList<string> arguments, Action<string> reportError, bool useJob = true)
    {
        LaunchPlan plan = Plan(launcherDirectory, arguments);
        try
        {
            // File.Exists collapses access denied and I/O errors into "missing". Keep
            // those failures distinguishable before advising a standard user to re-extract.
            if ((File.GetAttributes(plan.AppExecutable) & FileAttributes.Directory) != 0)
                throw new FileNotFoundException();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            reportError(MissingAppMessage(plan.AppExecutable));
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
