using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using PaRuX.Contracts;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services
{
    /// <summary>
    /// Read-only desktop hardware visibility: actual NVIDIA VRAM (via nvidia-smi, since llama.cpp
    /// itself is started by PaRuX.Server's LocalAiProcessManager as a separate process, not linked
    /// into PaRuX) and system RAM (via GlobalMemoryStatusEx).
    ///
    /// This class intentionally remains a monitor rather than a second resource orchestrator.
    /// Dynamic model residency/load-unload decisions are already Core-owned by LocalAiProcessManager,
    /// HotModelPoolCatalog, Execution Profiles and the text/media resource coordinators. Keeping this
    /// UI-facing probe read-only avoids competing policy loops making contradictory residency choices.
    /// </summary>
    public static class ResourceMonitorService
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

        private static readonly ResourceMonitorInventoryCache Inventory = new(
            ct => RuntimeManagerClient.Current.GetStatusAsync(ct), TimeProvider.System);

        public static async Task<ResourceSnapshot> GetSnapshotAsync(CancellationToken ct)
        {
            var snapshot = new ResourceSnapshot { CoreHardwareProbeAttempted = true };
            PopulateRam(snapshot);
            // Run the OS telemetry probe and Core profile discovery concurrently.
            // Neither source waits for the other: slow NVIDIA tooling must not
            // double the latency on Intel/AMD or CPU-only laptops.
            Task<RuntimeManagerHardwareStatus?> inventoryTask = TryGetInventoryAsync(ct);
            var cli = await PopulateGpuAsync(snapshot, ct).ConfigureAwait(false);
            RuntimeManagerHardwareStatus? status = await inventoryTask.ConfigureAwait(false);
            if (status != null)
                ResourceHardwareSnapshotMapper.Apply(snapshot, status, cli);
            return snapshot;
        }

        /// <summary>Core status is optional for diagnostics. Timeouts or an offline
        /// server do not prevent returning OS RAM or real GPU telemetry.</summary>
        private static Task<RuntimeManagerHardwareStatus?> TryGetInventoryAsync(CancellationToken ct) =>
            Inventory.GetAsync(ct);

        private static void PopulateRam(ResourceSnapshot snapshot)
        {
            try
            {
                var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
                if (!GlobalMemoryStatusEx(ref status)) return;

                snapshot.RamTotalMb = (long)(status.ullTotalPhys / 1024 / 1024);
                snapshot.RamUsedMb = snapshot.RamTotalMb - (long)(status.ullAvailPhys / 1024 / 1024);
                snapshot.RamAvailable = true;
                if (status.ullTotalPhys > 0 && status.ullAvailPhys <= status.ullTotalPhys)
                    snapshot.RamAvailablePhysicalMib = (long)(status.ullAvailPhys / 1024 / 1024);
            }
            catch (Exception ex)
            {
                Log.Write("ResourceMonitorService.PopulateRam failed: " + ex.Message);
            }
        }

        private static async Task<ResourceHardwareSnapshotMapper.NvidiaTelemetrySample?> PopulateGpuAsync(
            ResourceSnapshot snapshot, CancellationToken ct)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "nvidia-smi",
                    Arguments = "--query-gpu=name,memory.used,memory.total,utilization.gpu --format=csv,noheader,nounits",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var process = new Process { StartInfo = psi };
                process.Start();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                char[] output = new char[ResourceHardwareSnapshotMapper.MaximumNvidiaOutputChars + 1];
                Task? drainError = null;
                try
                {
                    // Bound stdout, and drain stderr without storing it. A capped
                    // stream is not a complete adapter sample.
                    drainError = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
                    int length = await process.StandardOutput.ReadBlockAsync(output.AsMemory(), timeout.Token).ConfigureAwait(false);
                    if (length == output.Length) return null;
                    await Task.WhenAll(process.WaitForExitAsync(timeout.Token), drainError).ConfigureAwait(false);
                    if (process.ExitCode != 0) return null;
                    var sample = ResourceHardwareSnapshotMapper.ReadNvidiaSample(new string(output, 0, length));
                    sample?.PopulateStandalone(snapshot);
                    return sample;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return null;
                }
                finally
                {
                    timeout.Cancel();
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                    catch { /* The process already exited or Windows refused termination. */ }
                    if (drainError != null)
                        await drainError.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // NVIDIA tooling is optional, not proof that no GPU is present.
                // The vendor-agnostic Core inventory remains a separate source.
                return null;
            }
        }
    }
}
