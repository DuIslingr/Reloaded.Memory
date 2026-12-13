using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct PointerValue
    {
        public int Number;

        [MarshalAs(UnmanagedType.LPStr)]
        public string Text;
    }

    // Above glibc's largest mmap threshold (32 MiB), so the string gets its own mapping and freeing it unmaps it.
    private const int MappedStringLength = 40 * 1024 * 1024;

    [Fact]
    public void WriteWithMarshalling_CurrentProcess_KeepsPointedToData()
    {
        if (!Polyfills.IsWindows() && !Polyfills.IsLinux())
            return;

        using var process = Process.GetCurrentProcess();
        var external = new ExternalMemory(process);
        var size = Marshal.SizeOf<PointerValue>();
        using DisposableMemoryAllocation<Reloaded.Memory.Memory> alloc = Reloaded.Memory.Memory.Instance.AllocateDisposable((nuint)size);

        var written = new PointerValue { Number = 42, Text = new string('x', 4096) + "end" };
        external.WriteWithMarshalling(alloc.Allocation.Address, written);
        try
        {
            var read = new PointerValue();
            external.ReadWithMarshalling(alloc.Allocation.Address, ref read);
            Assert.Equal(written.Number, read.Number);
            Assert.Equal(written.Text, read.Text);
        }
        finally
        {
            // The written copy owns the string, as with Memory.WriteWithMarshalling.
            Marshal.DestroyStructure<PointerValue>((nint)alloc.Allocation.Address);
        }
    }

    [Fact]
    public void WriteWithMarshalling_OtherProcess_FreesPointedToData()
    {
        if (!Polyfills.IsLinux())
            return;

        using var child = Process.Start(new ProcessStartInfo("sleep", "60") { UseShellExecute = false })!;
        try
        {
            // The bottom of the child's stack mapping is far below its stack pointer and never used by sleep.
            var stackLine = File.ReadAllLines($"/proc/{child.Id}/maps").First(x => x.EndsWith("[stack]"));
            var target = (nuint)Convert.ToUInt64(stackLine.Substring(0, stackLine.IndexOf('-')), 16);

            var external = new ExternalMemory(child);
            external.WriteWithMarshalling(target, new PointerValue { Number = 1, Text = new string('x', MappedStringLength) });

            // The child received a pointer into this process. The string it pointed to must be gone.
            var stringPtr = external.Read<nuint>(target + (nuint)Marshal.OffsetOf<PointerValue>(nameof(PointerValue.Text)).ToInt64());
            Assert.NotEqual((nuint)0, stringPtr);

            // Freeing unmaps it. Something else in this process may map the hole again straight away,
            // but it will not hold the string's contents.
            using var self = Process.GetCurrentProcess();
            var buffer = new byte[16];
            try
            {
                new ExternalMemory(self).ReadRaw(stringPtr, buffer);
                Assert.False(buffer.All(x => x == (byte)'x'), "The marshalled string was not freed.");
            }
            catch (MemoryException)
            {
                // Unmapped.
            }
        }
        finally
        {
            child.Kill();
        }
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
