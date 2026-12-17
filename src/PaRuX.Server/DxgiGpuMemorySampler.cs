using System.Runtime.InteropServices;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// One OS-reported local video-memory sample for a physical adapter (DXGI
/// IDXGIAdapter3.QueryVideoMemoryInfo, LOCAL segment group). <see cref="BudgetBytes"/> is the
/// memory the OS currently lets this process use (it shrinks under cross-process pressure);
/// <see cref="CurrentUsageBytes"/> is what THIS process already uses (not system-wide).
/// <see cref="SystemDedicatedUsageBytes"/> is the system-wide PDH "GPU Adapter Memory" dedicated
/// usage for a sole canonical primary physical counter under the adapter LUID
/// (null when unavailable or ambiguous). The LUID is boot-scoped and
/// held in memory only; it is never persisted or fingerprinted.
/// </summary>
internal sealed record GpuAdapterMemorySample(
    uint VendorId,
    uint DeviceId,
    string Name,
    long DedicatedBytes,
    long BudgetBytes,
    long CurrentUsageBytes,
    DateTime SampledUtc,
    long Luid = 0,
    long? SystemDedicatedUsageBytes = null);

internal interface IGpuAdapterMemorySampler
{
    /// <summary>Returns one sample per hardware adapter that could be queried. Adapters whose
    /// query fails are omitted (unknown), never reported as zero-used.</summary>
    IReadOnlyList<GpuAdapterMemorySample> Sample();
}

internal sealed class NoGpuAdapterMemorySampler : IGpuAdapterMemorySampler
{
    public static readonly NoGpuAdapterMemorySampler Instance = new();
    public IReadOnlyList<GpuAdapterMemorySample> Sample() => Array.Empty<GpuAdapterMemorySample>();
}

/// <summary>Publishes local budgets and joined system usage only for one current DXGI topology.</summary>
internal static class DxgiMemoryObservation
{
    internal readonly record struct Slot(bool Exhausted, GpuAdapterMemorySample? Sample = null);

    internal static IReadOnlyList<GpuAdapterMemorySample> Capture(Func<bool> isCurrent, Func<int, Slot> read,
        Func<IReadOnlyList<GpuAdapterMemorySample>, IReadOnlyList<KeyValuePair<string, long>>?> readSystemUsage)
    {
        RequireCurrent();
        var result = new List<GpuAdapterMemorySample>();
        for (int index = 0; index <= DxgiAdapterSnapshot.MaximumAdapters; index++)
        {
            Slot slot = read(index);
            if (slot.Exhausted)
            {
                RequireCurrent();
                if (result.Count == 0) return result;
                var usage = readSystemUsage(result);
                GpuAdapterMemorySample[] joined = result.Select(row => row with
                {
                    SystemDedicatedUsageBytes = usage is null ? null : PdhMemoryCounterValues.TryMatchLuid(usage, row.Luid)
                }).ToArray();
                RequireCurrent();
                return joined;
            }
            if (index == DxgiAdapterSnapshot.MaximumAdapters)
                throw new InvalidDataException("DXGI memory adapter scan exceeds its observation limit.");
            if (slot.Sample is { } sample) result.Add(sample);
        }
        throw new InvalidDataException("DXGI memory adapter scan has no terminal observation.");

        void RequireCurrent()
        {
            if (!isCurrent())
                throw new InvalidDataException("DXGI adapter topology changed during memory observation.");
        }
    }
}

/// <summary>Read-only DXGI 1.4 query. No Direct3D device is created and no memory reservation is
/// set, so sampling has no GPU side effects.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class DxgiGpuMemorySampler : IGpuAdapterMemorySampler, IDisposable
{
    private readonly bool _nonNvidiaDiscreteOnly;
    private readonly PdhGpuAdapterMemory _pdh = new();

    /// <param name="nonNvidiaDiscreteOnly">Production default: only AMD/Intel adapters with more
    /// than 2 GiB independent dedicated memory are sampled (NVIDIA uses nvidia-smi).
    /// Firmware-reserved UMA is excluded. Where none qualify, no DXGI memory
    /// query and no PDH work is done.</param>
    public DxgiGpuMemorySampler(bool nonNvidiaDiscreteOnly = true) => _nonNvidiaDiscreteOnly = nonNvidiaDiscreteOnly;

    public void Dispose() => _pdh.Dispose();

    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
    private const uint DxgiAdapterFlagSoftware = 0x2;
    private const int SegmentGroupLocal = 0;

    public IReadOnlyList<GpuAdapterMemorySample> Sample()
    {
        Guid iid = typeof(IDXGIFactory1).GUID;
        int hr = CreateDXGIFactory1(ref iid, out IDXGIFactory1 factory);
        try
        {
            Marshal.ThrowExceptionForHR(hr);
            if (factory is null) throw new InvalidDataException("DXGI did not return a memory adapter factory.");
            return DxgiMemoryObservation.Capture(factory.IsCurrent, index => ReadAdapter(factory, index), ReadSystemUsage);
        }
        finally
        {
            if (factory is not null && Marshal.IsComObject(factory)) Marshal.FinalReleaseComObject(factory);
        }
    }

    private DxgiMemoryObservation.Slot ReadAdapter(IDXGIFactory1 factory, int index)
    {
        int hr = factory.EnumAdapters1((uint)index, out object adapterObject);
        try
        {
            if (hr == DxgiErrorNotFound) return new(Exhausted: true);
            Marshal.ThrowExceptionForHR(hr);
            if (adapterObject is null) throw new InvalidDataException("DXGI did not return the enumerated memory adapter.");

            // This extra slot establishes completeness without probing an
            // adapter beyond the bounded limit.
            if (index == DxgiAdapterSnapshot.MaximumAdapters || adapterObject is not IDXGIAdapter3 adapter)
                return default;
            Marshal.ThrowExceptionForHR(adapter.GetDesc1(out DXGI_ADAPTER_DESC1 desc));
            if ((desc.Flags & DxgiAdapterFlagSoftware) != 0) return default;
            string name = (desc.Description ?? string.Empty).TrimEnd('\0', ' ');
            long dedicated = Saturate(desc.DedicatedVideoMemory.ToUInt64());
            if (_nonNvidiaDiscreteOnly && !GpuMemoryTopology.IsNonNvidiaDiscreteMemoryTarget(
                    new GpuAdapterStatus
                    {
                        VendorId = desc.VendorId, Name = name, DedicatedVideoMemoryBytes = dedicated,
                        SharedSystemMemoryBytes = Saturate(desc.SharedSystemMemory.ToUInt64())
                    }))
                return default;
            if (adapter.QueryVideoMemoryInfo(0, SegmentGroupLocal, out DXGI_QUERY_VIDEO_MEMORY_INFO info) < 0)
                return default;
            return new(Exhausted: false, new GpuAdapterMemorySample(
                desc.VendorId, desc.DeviceId, name, dedicated,
                Saturate(info.Budget), Saturate(info.CurrentUsage), DateTime.UtcNow, desc.AdapterLuid, null));
        }
        finally
        {
            if (adapterObject is not null && Marshal.IsComObject(adapterObject)) Marshal.FinalReleaseComObject(adapterObject);
        }
    }

    private IReadOnlyList<KeyValuePair<string, long>>? ReadSystemUsage(IReadOnlyList<GpuAdapterMemorySample> rows)
    {
        IReadOnlyList<KeyValuePair<string, long>>? usage = _pdh.Read();
        // New adapter since the persistent query was expanded: reopen once and retry.
        // Reopen only when an instance is ABSENT; an ambiguous match is not fixed by reopening.
        if (usage is null || rows.Any(r => PdhMemoryCounterValues.Match(usage, r.Luid, out _) == PdhLuidMatch.Absent))
            usage = _pdh.Reset().Read();
        return usage;
    }

    private static long Saturate(ulong value) => value > long.MaxValue ? long.MaxValue : (long)value;

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(
        ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IDXGIFactory1 ppFactory);

    [ComImport, Guid("770AAE78-F26F-4DBA-A829-253C83D1B387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);
        [PreserveSig] int EnumAdapters(uint adapter, out IntPtr ppAdapter);
        [PreserveSig] int MakeWindowAssociation(IntPtr windowHandle, uint flags);
        [PreserveSig] int GetWindowAssociation(out IntPtr windowHandle);
        [PreserveSig] int CreateSwapChain(IntPtr device, IntPtr desc, out IntPtr swapChain);
        [PreserveSig] int CreateSoftwareAdapter(IntPtr module, out IntPtr adapter);
        [PreserveSig] int EnumAdapters1(uint adapter, [MarshalAs(UnmanagedType.Interface)] out object ppAdapter);
        [PreserveSig]
        [return: MarshalAs(UnmanagedType.Bool)]
        bool IsCurrent();
    }

    // Full vtable through IDXGIAdapter3 (COM interface inheritance is flattened by slot order).
    [ComImport, Guid("645967A4-1392-4310-A798-8053CE3E93FD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter3
    {
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);
        [PreserveSig] int EnumOutputs(uint output, out IntPtr ppOutput);
        [PreserveSig] int GetDesc(IntPtr desc);
        [PreserveSig] int CheckInterfaceSupport(ref Guid interfaceName, out long umdVersion);
        [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 desc);
        [PreserveSig] int GetDesc2(IntPtr desc);
        [PreserveSig] int RegisterHardwareContentProtectionTeardownStatusEvent(IntPtr hEvent, out uint cookie);
        [PreserveSig] void UnregisterHardwareContentProtectionTeardownStatus(uint cookie);
        [PreserveSig] int QueryVideoMemoryInfo(uint nodeIndex, int memorySegmentGroup,
            out DXGI_QUERY_VIDEO_MEMORY_INFO info);
        [PreserveSig] int SetVideoMemoryReservation(uint nodeIndex, int memorySegmentGroup, ulong reservation);
        [PreserveSig] int RegisterVideoMemoryBudgetChangeNotificationEvent(IntPtr hEvent, out uint cookie);
        [PreserveSig] void UnregisterVideoMemoryBudgetChangeNotification(uint cookie);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_QUERY_VIDEO_MEMORY_INFO
    {
        public ulong Budget;
        public ulong CurrentUsage;
        public ulong AvailableForReservation;
        public ulong CurrentReservation;
    }
}

/// <summary>System-wide dedicated GPU memory usage from the Windows "GPU Adapter Memory" PDH
/// counter set (what Task Manager shows). Unlike DXGI CurrentUsage it includes every process,
/// including llama-server children. Any failure yields null (unknown), never zero.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class PdhGpuAdapterMemory : IDisposable
{
    private const uint PdhFmtLarge = 0x400;
    private const uint PdhMoreData = 0x800007D2;
    private const string CounterPath = @"\GPU Adapter Memory(*)\Dedicated Usage";
    private readonly object _gate = new(); // PDH query handles are not thread-safe
    private IntPtr _query;
    private IntPtr _counter;
    private readonly PdhCounterArrayBuffer _arrayBuffer = new();
    private bool _disposed;

    /// <summary>Reuses one query handle for the process lifetime; null on any failure.</summary>
    internal IReadOnlyList<KeyValuePair<string, long>>? Read()
    {
        lock (_gate)
        {
            try
            {
                if (_disposed || !EnsureOpen()) return null;
                if (PdhCollectQueryData(_query) != 0) return null;
                uint size = 0, count = 0;
                if (PdhGetFormattedCounterArrayW(_counter, PdhFmtLarge, ref size, ref count, IntPtr.Zero) != PdhMoreData
                    || size == 0 || size > PdhCounterArrayBuffer.MaximumBytes) return null;
                uint announced = size;
                nint buffer = _arrayBuffer.Get(announced);
                // Offer only the announced size, not the retained capacity. Stale
                // bytes at the end of a larger allocation never qualify as a name.
                if (PdhGetFormattedCounterArrayW(_counter, PdhFmtLarge, ref size, ref count, buffer) != 0) return null;
                int stride = IntPtr.Size == 8 ? 24 : 16;
                if (!PdhMemoryCounterValues.IsCompleteArray(announced, size, count, stride)) return null;
                int valueOffset = IntPtr.Size == 8 ? 16 : 8;
                var result = new List<KeyValuePair<string, long>>((int)count);
                for (int i = 0; i < count; i++)
                {
                    IntPtr item = buffer + i * stride;
                    // A name outside the returned array buffer cannot be safely
                    // attributed. Do not retain apparently independent readings.
                    string? name = PdhMemoryCounterValues.ReadInstanceName(
                        buffer, size, count, stride, Marshal.ReadIntPtr(item));
                    if (name is null) return null;
                    uint status = (uint)Marshal.ReadInt32(item, IntPtr.Size);
                    long value = Marshal.ReadInt64(item, valueOffset);
                    // Keep all named rows, including duplicate or unusable readings.
                    // Dropping one could turn an ambiguous LUID into a trusted value.
                    result.Add(new(name, PdhMemoryCounterValues.Decode(status, value)));
                }
                return result;
            }
            catch { return null; }
        }
    }

    internal PdhGpuAdapterMemory Reset()
    {
        lock (_gate)
        {
            CloseLocked();
            _arrayBuffer.Release();
        }
        return this;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            CloseLocked();
            _arrayBuffer.Release();
        }
    }

    private bool EnsureOpen()
    {
        if (_query != IntPtr.Zero) return true;
        if (PdhOpenQueryW(null, IntPtr.Zero, out IntPtr query) != 0) return false;
        if (PdhAddEnglishCounterW(query, CounterPath, IntPtr.Zero, out IntPtr counter) != 0)
        {
            PdhCloseQuery(query);
            return false;
        }
        _query = query;
        _counter = counter;
        return true;
    }

    private void CloseLocked()
    {
        if (_query != IntPtr.Zero) PdhCloseQuery(_query);
        _query = IntPtr.Zero;
        _counter = IntPtr.Zero;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? source, IntPtr userData, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize,
        ref uint itemCount, IntPtr buffer);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);
}

internal enum PdhLuidMatch { Absent, Ambiguous, Invalid, Found }

/// <summary>Owned scratch for one serialized PDH query. A caller must hold the query lock.</summary>
internal sealed class PdhCounterArrayBuffer
{
    internal const uint MaximumBytes = 4 * 1024 * 1024;
    private nint _buffer;
    private uint _capacity;

    internal nint Get(uint required)
    {
        if (required == 0 || required > MaximumBytes)
            throw new ArgumentOutOfRangeException(nameof(required));
        if (required <= _capacity) return _buffer;
        // Allocate first: if the new allocation fails, the old one is still owned
        // and can service the next smaller request without a second failure.
        nint replacement = Marshal.AllocHGlobal((int)required);
        Release();
        _capacity = required;
        _buffer = replacement;
        return _buffer;
    }

    internal void Release()
    {
        if (_buffer != 0) Marshal.FreeHGlobal(_buffer);
        _buffer = 0;
        _capacity = 0;
    }
}

internal static class PdhMemoryCounterValues
{
    internal static bool IsCompleteArray(uint allocated, uint returnedBytes, uint items, int stride) =>
        stride is 16 or 24 && returnedBytes > 0 && returnedBytes <= allocated && items <= 256
        && (ulong)items * (uint)stride <= returnedBytes;

    internal static string? ReadInstanceName(nint buffer, uint bytes, uint items, int stride, nint address)
    {
        const uint maximumBytes = 4 * 1024 * 1024;
        const int maximumCharacters = 256;
        if (buffer == 0 || address == 0 || bytes > maximumBytes
            || !IsCompleteArray(bytes, bytes, items, stride))
            return null;

        // Work in unsigned addresses so the range test neither overflows nor
        // turns an address before the allocation into a small positive index.
        nuint start = (nuint)buffer;
        nuint name = (nuint)address;
        if (name < start) return null;
        nuint offset = name - start;
        if (offset < (nuint)items * (uint)stride || offset >= bytes || (offset & 1u) != 0)
            return null;

        int startOffset = (int)offset;
        int availableCharacters = ((int)bytes - startOffset) / sizeof(char);
        // Look only in the proven buffer; allow a single terminator after the
        // final supported character, never an arbitrarily long native scan.
        int inspect = Math.Min(availableCharacters, maximumCharacters + 1);
        for (int i = 0; i < inspect; i++)
            if (Marshal.ReadInt16(buffer, startOffset + i * sizeof(char)) == 0)
                return i == 0 ? null : Marshal.PtrToStringUni(buffer + startOffset, i);
        return null;
    }

    // PDH_CSTATUS_VALID_DATA (0) and PDH_CSTATUS_NEW_DATA (1) are both successful:
    // https://learn.microsoft.com/windows/win32/perfctrs/checking-pdh-interface-return-values
    internal static long Decode(uint status, long bytes) => status is 0 or 1 && bytes >= 0 ? bytes : -1;

    /// <summary>The DXGI sampler only queries node zero. Require a sole canonical
    /// "luid_0x00000000_0x0000D2F1_phys_0" instance and do not infer that a lone other
    /// physical index describes the primary adapter budget. This is not a multi-node mapping.</summary>
    internal static long? TryMatchLuid(IEnumerable<KeyValuePair<string, long>> byInstance, long luid) =>
        Match(byInstance, luid, out long value) == PdhLuidMatch.Found ? value : null;

    internal static PdhLuidMatch Match(IEnumerable<KeyValuePair<string, long>> byInstance, long luid, out long value)
    {
        value = 0;
        if (luid == 0) return PdhLuidMatch.Invalid;
        uint high = (uint)((ulong)luid >> 32), low = (uint)((ulong)luid & 0xFFFFFFFF);
        string prefix = $"luid_0x{high:X8}_0x{low:X8}_phys_";
        PdhLuidMatch match = PdhLuidMatch.Absent;
        foreach (KeyValuePair<string, long> entry in byInstance)
        {
            if (entry.Key is not { } name || !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (match != PdhLuidMatch.Absent)
            {
                value = 0;
                return PdhLuidMatch.Ambiguous;
            }
            if (entry.Value < 0 || !name.AsSpan(prefix.Length).SequenceEqual("0"))
                match = PdhLuidMatch.Invalid;
            else
            {
                match = PdhLuidMatch.Found;
                value = entry.Value;
            }
        }
        return match;
    }
}
