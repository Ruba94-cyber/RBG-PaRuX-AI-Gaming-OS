using System.Runtime.InteropServices;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PdhCounterArrayBufferTests
{
    [Fact]
    public void Reuses_scratch_until_it_grows_or_the_query_releases_it()
    {
        var owned = new PdhCounterArrayBuffer();
        try
        {
            nint initial = owned.Get(128);
            Marshal.WriteInt32(initial, 73);
            Assert.Equal(initial, owned.Get(128));
            Assert.Equal(initial, owned.Get(32));
            Assert.Equal(73, Marshal.ReadInt32(owned.Get(128)));

            nint larger = owned.Get(256);
            Assert.NotEqual(initial, larger);
            Assert.Equal(larger, owned.Get(129));
            owned.Release();
            owned.Release();
            Assert.NotEqual(nint.Zero, owned.Get(64));
        }
        finally { owned.Release(); }
    }

    [Fact]
    public void Refusing_invalid_capacity_preserves_the_existing_buffer()
    {
        var owned = new PdhCounterArrayBuffer();
        try
        {
            nint initial = owned.Get(16);
            Marshal.WriteInt32(initial, 73);
            Assert.Throws<ArgumentOutOfRangeException>(() => owned.Get(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => owned.Get(PdhCounterArrayBuffer.MaximumBytes + 1));
            Assert.Equal(initial, owned.Get(16));
            Assert.Equal(73, Marshal.ReadInt32(initial));
        }
        finally { owned.Release(); }
    }
}
