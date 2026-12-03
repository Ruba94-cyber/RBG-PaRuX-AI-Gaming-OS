using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.Knowledge;

namespace PaRuX.Server;

public sealed class ServerState
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public const string DefaultEndpoint = "http://127.0.0.1:51123";

    public const int PreferredPort = 51123;

    /// <summary>Port Core actually listens on. 51123 unless Windows reserved it (Hyper-V/WSL2/Docker excluded
    /// port ranges) or another program owns it; then a free loopback port is used and published in the bootstrap file.</summary>
    public static int CorePort { get; private set; } = PreferredPort;

    public string Endpoint => "http://127.0.0.1:" + CorePort.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Picks the Core port by really binding it on both loopback families, which also detects
    /// Windows excluded port ranges that an active-listener scan cannot see.</summary>
    public static int ChooseCorePort()
    {
        CorePort = CanBindLoopback(PreferredPort) ? PreferredPort : FindFreeLoopbackPort();
        return CorePort;
    }

    public const int PreferredTunnelPort = 51125;

    /// <summary>Loopback port reserved for traffic that arrives through the Internet tunnel (never the Core port). A stable
    /// number is preferred because a named tunnel's hostname is configured in Cloudflare to forward to it.</summary>
    public static int ChooseTunnelPort()
    {
        if (PreferredTunnelPort != CorePort && CanBindLoopback(PreferredTunnelPort)) return PreferredTunnelPort;
        for (int attempt = 0; attempt < 20; attempt++)
        {
            int port = FindFreeLoopbackPort();
            if (port != CorePort && port != PreferredPort) return port;
        }
        return 0;
    }

    private static bool CanBindLoopback(int port)
    {
        foreach (System.Net.IPAddress address in new[] { System.Net.IPAddress.Loopback, System.Net.IPAddress.IPv6Loopback })
        {
            try
            {
                using var probe = new System.Net.Sockets.TcpListener(address, port);
                probe.Start();
                probe.Stop();
            }
            catch (System.Net.Sockets.SocketException e)
                when (e.SocketErrorCode is System.Net.Sockets.SocketError.AddressFamilyNotSupported
                    or System.Net.Sockets.SocketError.AddressNotAvailable
                    or System.Net.Sockets.SocketError.ProtocolNotSupported)
            {
                // IPv6 loopback may be disabled; Kestrel's localhost binding tolerates that too.
            }
            catch (System.Net.Sockets.SocketException)
            {
                return false;
            }
        }
        return true;
    }

    private static int FindFreeLoopbackPort()
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start();
            int port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            if (CanBindLoopback(port)) return port;
        }
        return PreferredPort;
    }
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public static string StateDirectory => Path.Combine(
        PaRuX.Contracts.PaRuXDataRoot.Path, "server");

    public static string BootstrapPath => Path.Combine(StateDirectory, "bootstrap.json");

    public static void TryWriteStartFailure(string message)
    {
        CoreStartFailure.TryWrite(PaRuXDataRoot.Path,
            Environment.GetEnvironmentVariable(CoreStartFailure.AttemptEnvironmentVariable), message);
    }

    /// <summary>Standard Portable only: false when the volume cannot restrict the bootstrap
    /// token to the current Windows user (for example exFAT). Null when not applicable.</summary>
    public bool? TokenProtectedForCurrentUser { get; private set; }

    internal const string CorporateStorageFailureMessage =
        "Corporate cannot protect its local server data. Move the extracted PaRuX folder " +
        "to an NTFS directory owned by your Windows account and try again.";

    /// <summary>Protects the same Corporate directories used by bootstrap before Core opens its stores.</summary>
    internal static void ProtectCorporateStorageBeforeUse()
    {
        if (!CorporateMode.IsActive || !OperatingSystem.IsWindows()) return;

        string dataRoot = PaRuXDataRoot.Path;
        string server = StateDirectory;
        string bootstrap = BootstrapPath;
        ProtectCorporateDirectories(dataRoot, server,
            // LinkTarget distinguishes symlinks and junctions from other reparse types such as
            // OneDrive placeholders. Preserve the existing Corporate directory and token policy.
            () => new DirectoryInfo(dataRoot).LinkTarget != null ||
                  new DirectoryInfo(server).LinkTarget != null ||
                  (File.Exists(bootstrap) && new FileInfo(bootstrap).LinkTarget != null),
            path => Directory.CreateDirectory(path),
            LocalFileProtection.RestrictToCurrentUser);
    }

    internal static void ProtectCorporateDirectories(string dataRoot, string server,
        Func<bool> hasLinkedPath, Action<string> ensureDirectory, Func<string, bool> restrict)
    {
        void RequireUnlinkedPath()
        {
            if (hasLinkedPath())
                throw new UnauthorizedAccessException(
                    "Corporate local data and bootstrap token cannot be stored through a junction or symbolic link.");
        }

        // Do not create a server folder through an already linked data path. Reinspect
        // after initialization and before applying the existing directory protection.
        RequireUnlinkedPath();
        ensureDirectory(server);
        RequireUnlinkedPath();
        if (!restrict(dataRoot) || !restrict(server))
            throw new UnauthorizedAccessException(CorporateStorageFailureMessage);
    }

    public void Publish()
    {
        // Recheck the same directory protection at publication; the early check alone
        // cannot make a later token publication safe if local storage changed.
        ProtectCorporateStorageBeforeUse();
        Directory.CreateDirectory(StateDirectory);
        var bootstrap = new ServerBootstrap
        {
            Endpoint = Endpoint,
            Token = Token,
            ProcessId = Environment.ProcessId,
            StartedUtc = DateTime.UtcNow
        };

        PublishAtomically(BootstrapPath, bootstrap);
        if (CorporateMode.IsActive && OperatingSystem.IsWindows() &&
            !LocalFileProtection.RestrictToCurrentUser(BootstrapPath))
        {
            RemoveIfOwned();
            throw new UnauthorizedAccessException(
                "Corporate could not protect bootstrap.json. The local Core token must never " +
                "be exposed to other Windows users.");
        }
        // A Standard Portable folder can also sit in a shared location (C:\Tools, a second
        // drive). Best effort: keep the bearer token readable by this Windows user only.
        // Unlike Corporate this never blocks startup, so exFAT/FAT USB sticks keep working.
        if (!CorporateMode.IsActive && OperatingSystem.IsWindows() &&
            PaRuXDataRoot.FindPortableDataRoot(AppContext.BaseDirectory) != null &&
            new DirectoryInfo(StateDirectory).LinkTarget == null)
        {
            TokenProtectedForCurrentUser = LocalFileProtection.RestrictToCurrentUser(StateDirectory)
                && LocalFileProtection.RestrictToCurrentUser(BootstrapPath);
        }
        // SEC-F08: bootstrap.json, remote-access.json and lan-certificate.pfx live in this folder. A custom
        // PARUX_DATA_ROOT can sit outside the per-user profile and inherit a broader ACL, so restrict it too.
        if (!CorporateMode.IsActive && OperatingSystem.IsWindows())
        {
            bool? shared = ProtectStateDirectoryIfShared(StateDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            // Surface a failure (FAT/exFAT, no ACL support) so status can report an unprotected folder; startup continues.
            if (shared.HasValue) TokenProtectedForCurrentUser = (TokenProtectedForCurrentUser ?? true) && shared.Value;
        }
        // Remove the pre-1.5.1 fixed-name staging file if a prior interrupted promotion left it.
        try { File.Delete(BootstrapPath + ".tmp"); } catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Restricts the state folder to the current user and SYSTEM when it is not already inside the per-user
    /// profile (where Windows already makes it user-private). Best effort, never fatal, never follows a link.
    /// Returns null when nothing was attempted (inside the profile, a link, missing, or a user root such as Documents
    /// that PaRuX does not own), true when the restriction was applied, false when it could not be applied.</summary>
    internal static bool? ProtectStateDirectoryIfShared(string stateDirectory, string localAppData)
    {
        try
        {
            if (!Directory.Exists(stateDirectory) || new DirectoryInfo(stateDirectory).LinkTarget != null) return null;
            string full = Path.GetFullPath(stateDirectory).TrimEnd('\\', '/');
            string profile = Path.GetFullPath(localAppData).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            if (full.StartsWith(profile, StringComparison.OrdinalIgnoreCase)) return null;
            // Never rewrite the ACL of a folder that belongs to the user rather than to PaRuX (AppData, Documents, ...).
            foreach (Environment.SpecialFolder special in new[]
            {
                Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.ApplicationData,
                Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.MyDocuments,
                Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyMusic,
                Environment.SpecialFolder.MyVideos, Environment.SpecialFolder.CommonApplicationData
            })
            {
                string user = Environment.GetFolderPath(special).TrimEnd('\\', '/');
                if (user.Length > 0 && full.Equals(user, StringComparison.OrdinalIgnoreCase)) return null;
            }
            return LocalFileProtection.RestrictToCurrentUser(full);
        }
        catch (Exception) { return false; }
    }

    internal static void PublishAtomically(string destinationPath, ServerBootstrap bootstrap)
    {
        string? directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        string temporary = destinationPath + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(bootstrap, JsonOptions));

        // Desktop polls the previous bootstrap while Core starts. Antivirus/indexers can also
        // hold a transient read handle. Promotion must remain atomic, but a single sharing
        // violation must not leave a healthy Core paired with stale credentials/PID forever.
        const int attempts = 20;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (File.Exists(destinationPath))
                    File.Replace(temporary, destinationPath, destinationBackupFileName: null);
                else
                    File.Move(temporary, destinationPath);
                break;
            }
            catch (IOException) when (attempt < attempts)
            {
                Thread.Sleep(25);
            }
            catch (UnauthorizedAccessException) when (attempt < attempts)
            {
                Thread.Sleep(25);
            }
        }
    }

    public void RemoveIfOwned()
    {
        try
        {
            if (!File.Exists(BootstrapPath)) return;
            ServerBootstrap? value = JsonSerializer.Deserialize<ServerBootstrap>(File.ReadAllText(BootstrapPath));
            if (value?.ProcessId == Environment.ProcessId) File.Delete(BootstrapPath);
        }
        catch
        {
            // A stale bootstrap is harmless and will be replaced on the next start.
        }
    }
}
