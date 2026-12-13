using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Reloaded.Memory.Interfaces;
using Reloaded.Memory.Structs;
using Reloaded.Memory.Utilities;
using Xunit;

namespace Reloaded.Memory.Tests.Tests.Memory;

/// <summary>
///     Tests <see cref="ExternalMemory" /> pointed at the test process itself, so they also run on Linux.
/// </summary>
#pragma warning disable CA1416 // Validate platform compatibility
public unsafe class ExternalMemorySelfTests
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MarshalledValue
    {
        public int Number;

        [MarshalAs(UnmanagedType.I1)]
        public bool Flag;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
        public int[] Values;
    }

    [Fact]
    public void ReadWithMarshalling_ValueType_RoundTrips()
    {
        if (!Polyfills.IsWindows() && !Polyfills.IsLinux())
            return;

        using var process = Process.GetCurrentProcess();
        var external = new ExternalMemory(process);
        var size = Marshal.SizeOf<MarshalledValue>();
        using DisposableMemoryAllocation<Reloaded.Memory.Memory> alloc = Reloaded.Memory.Memory.Instance.AllocateDisposable((nuint)size);

        var written = new MarshalledValue { Number = 1234, Flag = true, Values = new[] { 1, 2, 3, 4 } };
        external.WriteWithMarshalling(alloc.Allocation.Address, written);

        var read = new MarshalledValue();
        external.ReadWithMarshalling(alloc.Allocation.Address, ref read);

        Assert.Equal(written.Number, read.Number);
        Assert.Equal(written.Flag, read.Flag);
        Assert.Equal(written.Values, read.Values);
    }
}
#pragma warning restore CA1416 // Validate platform compatibility
