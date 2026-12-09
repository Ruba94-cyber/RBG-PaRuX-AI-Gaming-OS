using System;
using System.Collections.Generic;
using System.IO;

namespace PaRuX.Services
{
    /// <summary>
    /// The multi-step desktop agent may only start registered GUI application
    /// binaries. This is a defense-in-depth guard *in addition to* the existing
    /// user-configured allowlist, task approval, execution revalidation and
    /// Windows process policy. It is not an OS sandbox: a renamed executable or
    /// a GUI app with dangerous arguments still requires stronger task grants.
    ///
    /// Scripts, shell protocol handlers and common interpreters must go through
    /// the separate sandboxed coding/command path, not open_app.
    /// </summary>
    internal static class ComputerUseAppLaunchPolicy
    {
        // A stored launch is the exact reviewed argument text, not permission
        // to use whichever arguments happen to be configured at execution.
        internal static bool MatchesReviewedArguments(string? reviewed, string? current) =>
            string.Equals(reviewed ?? string.Empty, current ?? string.Empty, StringComparison.Ordinal);

        internal enum LaunchObservation { Running, AcceptedBuiltIn, Exited, Unavailable }

        internal static LaunchObservation ClassifyLaunchObservation(bool? alive, bool builtIn) => alive switch
        {
            true => LaunchObservation.Running,
            false when builtIn => LaunchObservation.AcceptedBuiltIn,
            false => LaunchObservation.Exited,
            null => LaunchObservation.Unavailable
        };


        private static readonly HashSet<string> CommandRunners =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "cmd.exe", "command.com", "powershell.exe", "pwsh.exe",
                "wscript.exe", "cscript.exe", "mshta.exe",
                "rundll32.exe", "regsvr32.exe", "msiexec.exe",
                "bash.exe", "sh.exe", "wsl.exe",
                "python.exe", "pythonw.exe", "py.exe", "node.exe",
                "perl.exe", "ruby.exe", "java.exe",
                "git.exe", "curl.exe", "wget.exe", "certutil.exe",
                "schtasks.exe", "reg.exe"
            };

        internal static bool IsAllowedConfiguredExecutable(string? executablePath)
        {
            if (string.IsNullOrWhiteSpace(executablePath)
                || executablePath.StartsWith(@"\\", StringComparison.Ordinal)
                || executablePath.StartsWith("//", StringComparison.Ordinal))
                return false; // UNC, device namespace and network-backed executables
            try
            {
                return Path.IsPathFullyQualified(executablePath)
                    && string.Equals(Path.GetExtension(executablePath), ".exe",
                        StringComparison.OrdinalIgnoreCase)
                    && !CommandRunners.Contains(Path.GetFileName(executablePath));
            }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
            catch (PathTooLongException) { return false; }
        }
    }
}
