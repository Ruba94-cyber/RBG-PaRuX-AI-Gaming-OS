using System.Runtime.InteropServices;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PdhInstanceNameBoundsTests
{
    [Fact]
    public void Reads_only_a_terminated_UTF16_name_after_the_returned_rows()
    {
        const string name = "luid_0x00000000_0x00000010_phys_0";
        nint buffer = Marshal.AllocHGlobal(256);
        try
        {
            byte[] written = System.Text.Encoding.Unicode.GetBytes(name + "\0");
            Marshal.Copy(written, 0, buffer + 48, written.Length);
            uint bytes = (uint)(48 + written.Length);
            Assert.Equal(name, PdhMemoryCounterValues.ReadInstanceName(buffer, bytes, 2, 24, buffer + 48));
            Assert.Null(PdhMemoryCounterValues.ReadInstanceName(buffer, bytes - 2, 2, 24, buffer + 48));
            Assert.Null(PdhMemoryCounterValues.ReadInstanceName(buffer, bytes, 2, 24, buffer + 46));
            Assert.Null(PdhMemoryCounterValues.ReadInstanceName(buffer, bytes, 2, 24, buffer + 49));
            Assert.Null(PdhMemoryCounterValues.ReadInstanceName(buffer, bytes, 2, 24, buffer - 2));
            Assert.Null(PdhMemoryCounterValues.ReadInstanceName(buffer, bytes, 2, 24, buffer + (int)bytes));
            Assert.Null(PdhMemoryCounterValues.ReadInstanceName(buffer, bytes, 2, 24, 0));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [Fact]
    public void Rejects_names_that_exceed_the_instance_limit_without_searching_further()
    {
        const int prefix = 24;
        byte[] written = System.Text.Encoding.Unicode.GetBytes(new string('f', 257) + "\0");
        nint buffer = Marshal.AllocHGlobal(prefix + written.Length);
        try
        {
            Marshal.Copy(written, 0, buffer + prefix, written.Length);
            uint bytes = (uint)(prefix + written.Length);
            Assert.Null(PdhMemoryCounterValues.ReadInstanceName(buffer, bytes, 1, prefix, buffer + prefix));
            Marshal.WriteInt16(buffer + prefix, 256 * sizeof(char), 0);
            Assert.Equal(256, PdhMemoryCounterValues.ReadInstanceName(buffer, bytes, 1, prefix, buffer + prefix)?.Length);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}
