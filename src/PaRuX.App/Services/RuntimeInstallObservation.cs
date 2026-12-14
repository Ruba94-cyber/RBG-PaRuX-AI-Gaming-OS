namespace PaRuX.Services
{
    internal static class RuntimeInstallObservation
    {
        // An interrupted job may be explicitly resumed, but the install currently
        // being observed is over. Return the receipt rather than polling it forever.
        internal static bool IsTerminal(string? stage) =>
            stage is "completed" or "failed" or "cancelled" or "interrupted";
    }
}
