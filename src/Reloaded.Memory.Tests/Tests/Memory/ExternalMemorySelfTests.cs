using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Reloaded.Memory.Exceptions;
using Reloaded.Memory.Interfaces;
using Reloaded.Memory.Native.Unix;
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

    [Fact]
    public void ReadAndWriteRaw_IntoInaccessiblePage_Throws()
    {
        // process_vm_readv/writev stop at the first inaccessible page and report how much they copied.
        if (!Polyfills.IsLinux())
            return;

        using var process = Process.GetCurrentProcess();
        var external = new ExternalMemory(process);
        var pageSize = Environment.SystemPageSize;
        MemoryAllocation alloc = Reloaded.Memory.Memory.Instance.Allocate((nuint)(pageSize * 2));
        try
        {
            Assert.Equal(0, Posix.mprotect(alloc.Address + (nuint)pageSize, (nuint)pageSize,
                UnixMemoryProtection.PROT_NONE));

            var buffer = new byte[pageSize * 2];
            Assert.Throws<MemoryException>(() => external.ReadRaw(alloc.Address, buffer));
            Assert.Throws<MemoryException>(() => external.WriteRaw(alloc.Address, buffer));
        }
        finally
        {
            Reloaded.Memory.Memory.Instance.Free(alloc);
        }
    }
}
#pragma warning restore CA1416 // Validate platform compatibility
