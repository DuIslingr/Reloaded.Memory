using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Reloaded.Memory.Enums;
using Reloaded.Memory.Exceptions;
using Reloaded.Memory.Interfaces;
using Reloaded.Memory.Native.Unix;
using Reloaded.Memory.Native.Windows;
using Reloaded.Memory.Structs;
using Reloaded.Memory.Utilities;
using Xunit;
using MemoryApi = Reloaded.Memory.Memory;

namespace Reloaded.Memory.Tests.Tests.Memory;

/// <summary>
///     Checks that SafeRead/SafeWrite/ChangeProtectionDisposable put back the protection each page had,
///     using the operating system's own view of the pages.
/// </summary>
#pragma warning disable CA1416 // Validate platform compatibility
public unsafe class ProtectionRestoreTests
{
    private static readonly int PageSize = Environment.SystemPageSize;

    [Fact]
    public void ChangeProtection_ReturnsPreviousProtection()
    {
        if (!CanCheckProtection())
            return;

        MemoryApi memory = MemoryApi.Instance;
        MemoryAllocation alloc = memory.Allocate((nuint)(PageSize * 2));
        try
        {
            memory.ChangeProtection(alloc.Address, PageSize, MemoryProtection.Read);

            // Unaligned address, as used when patching code.
            var old = memory.ChangeProtection(alloc.Address + 3, 8, MemoryProtection.ReadWriteExecute);
            Assert.Equal(MemoryProtection.Read.ToCurrentPlatform(), old);
            Assert.Equal(MemoryProtection.ReadWriteExecute, GetProtection(alloc.Address));
        }
        finally
        {
            memory.Free(alloc);
        }
    }

    [Fact]
    public void SafeWrite_UnalignedReadOnly_WritesAndRestores()
    {
        if (!CanCheckProtection())
            return;

        MemoryApi memory = MemoryApi.Instance;
        MemoryAllocation alloc = memory.Allocate((nuint)(PageSize * 2));
        try
        {
            memory.ChangeProtection(alloc.Address, PageSize * 2, MemoryProtection.Read);

            var data = new byte[] { 1, 2, 3, 4 };
            memory.SafeWrite(alloc.Address + 5, data);

            Assert.Equal(data, new ReadOnlySpan<byte>((void*)(alloc.Address + 5), data.Length).ToArray());
            Assert.Equal(MemoryProtection.Read, GetProtection(alloc.Address));
            Assert.Equal(MemoryProtection.Read, GetProtection(alloc.Address + (nuint)PageSize));
        }
        finally
        {
            memory.Free(alloc);
        }
    }

    [Fact]
    public void SafeWrite_AcrossDifferentProtections_RestoresEachPage()
    {
        if (!CanCheckProtection())
            return;

        MemoryApi memory = MemoryApi.Instance;
        MemoryAllocation alloc = memory.Allocate((nuint)(PageSize * 2));
        try
        {
            var secondPage = alloc.Address + (nuint)PageSize;
            memory.ChangeProtection(alloc.Address, PageSize, MemoryProtection.Read | MemoryProtection.Write);
            memory.ChangeProtection(secondPage, PageSize, MemoryProtection.Read);

            var data = new byte[] { 9, 8, 7, 6 };
            memory.SafeWrite(secondPage - 2, data);

            Assert.Equal(data, new ReadOnlySpan<byte>((void*)(secondPage - 2), data.Length).ToArray());
            Assert.Equal(MemoryProtection.Read | MemoryProtection.Write, GetProtection(alloc.Address));
            Assert.Equal(MemoryProtection.Read, GetProtection(secondPage));
        }
        finally
        {
            memory.Free(alloc);
        }
    }

    [Fact]
    public void ChangeProtectionDisposable_AcrossDifferentProtections_RestoresEachPage()
    {
        if (!CanCheckProtection())
            return;

        MemoryApi memory = MemoryApi.Instance;
        MemoryAllocation alloc = memory.Allocate((nuint)(PageSize * 2));
        try
        {
            var secondPage = alloc.Address + (nuint)PageSize;
            memory.ChangeProtection(alloc.Address, PageSize, MemoryProtection.Read | MemoryProtection.Execute);
            memory.ChangeProtection(secondPage, PageSize, MemoryProtection.Read | MemoryProtection.Write);

            using (DisposableMemoryProtection<MemoryApi> protection =
                   memory.ChangeProtectionDisposable(alloc.Address + 1, PageSize, MemoryProtection.ReadWriteExecute))
            {
                Assert.Equal((MemoryProtection.Read | MemoryProtection.Execute).ToCurrentPlatform(),
                    protection.OriginalProtection);
                Assert.Equal(MemoryProtection.ReadWriteExecute, GetProtection(alloc.Address));
                Assert.Equal(MemoryProtection.ReadWriteExecute, GetProtection(secondPage));
            }

            Assert.Equal(MemoryProtection.Read | MemoryProtection.Execute, GetProtection(alloc.Address));
            Assert.Equal(MemoryProtection.Read | MemoryProtection.Write, GetProtection(secondPage));
        }
        finally
        {
            memory.Free(alloc);
        }
    }

    [Fact]
    public void SafeRead_NoAccessPage_ReadsAndRestores()
    {
        if (!CanCheckProtection())
            return;

        MemoryApi memory = MemoryApi.Instance;
        MemoryAllocation alloc = memory.Allocate((nuint)PageSize);
        try
        {
            *(int*)(alloc.Address + 8) = 0x12345678;
            nuint noAccess = Polyfills.IsWindows()
                ? (nuint)Kernel32.MEM_PROTECTION.PAGE_NOACCESS
                : (nuint)UnixMemoryProtection.PROT_NONE;
            memory.ChangeProtectionRaw(alloc.Address, PageSize, noAccess);

            var buffer = new byte[4];
            memory.SafeRead(alloc.Address + 8, buffer);

            Assert.Equal(0x12345678, BitConverter.ToInt32(buffer, 0));
            Assert.Equal((MemoryProtection)0, GetProtection(alloc.Address));
        }
        finally
        {
            memory.Free(alloc);
        }
    }

    [Fact]
    public void SafeRead_ReadablePage_KeepsProtection()
    {
        if (!CanCheckProtection())
            return;

        MemoryApi memory = MemoryApi.Instance;
        MemoryAllocation alloc = memory.Allocate((nuint)PageSize);
        try
        {
            *(int*)alloc.Address = 42;
            memory.ChangeProtection(alloc.Address, PageSize, MemoryProtection.Read);

            var buffer = new byte[4];
            memory.SafeRead(alloc.Address, buffer);

            Assert.Equal(42, BitConverter.ToInt32(buffer, 0));
            Assert.Equal(MemoryProtection.Read, GetProtection(alloc.Address));
        }
        finally
        {
            memory.Free(alloc);
        }
    }

    [Fact]
    public void ChangeProtectionDisposable_MoreAlternatingPartsThanStackBuffer_RestoresEachPage()
    {
        if (!CanCheckProtection())
            return;

        MemoryApi memory = MemoryApi.Instance;
        var pages = MemoryRegions.MaxRegions + 1;
        MemoryAllocation alloc = memory.Allocate((nuint)(PageSize * pages));
        try
        {
            SetAlternatingProtection(memory, alloc.Address, pages);

            using (memory.ChangeProtectionDisposable(alloc.Address, PageSize * pages, MemoryProtection.ReadWriteExecute))
                Assert.Equal(MemoryProtection.ReadWriteExecute, GetProtection(alloc.Address + (nuint)PageSize));

            AssertAlternatingProtection(alloc.Address, pages);
        }
        finally
        {
            memory.Free(alloc);
        }
    }

    [Fact]
    public void SafeWrite_MoreAlternatingPartsThanStackBuffer_WritesAndRestoresEachPage()
    {
        if (!CanCheckProtection())
            return;

        MemoryApi memory = MemoryApi.Instance;
        var pages = MemoryRegions.MaxRegions + 1;
        MemoryAllocation alloc = memory.Allocate((nuint)(PageSize * pages));
        try
        {
            SetAlternatingProtection(memory, alloc.Address, pages);

            var data = new byte[PageSize * pages];
            for (var x = 0; x < data.Length; x++)
                data[x] = (byte)x;

            memory.SafeWrite(alloc.Address, data);

            Assert.Equal(data, new ReadOnlySpan<byte>((void*)alloc.Address, data.Length).ToArray());
            AssertAlternatingProtection(alloc.Address, pages);
        }
        finally
        {
            memory.Free(alloc);
        }
    }

    [Fact]
    public void ChangeProtectionRaw_EmptyOrNegativeSizeAtUnalignedAddress_DoesNotChangePage()
    {
        if (!Polyfills.IsLinux())
            return;

        MemoryApi memory = MemoryApi.Instance;
        MemoryAllocation alloc = memory.Allocate((nuint)PageSize);
        try
        {
            var before = GetProtection(alloc.Address);
            var readOnly = MemoryProtection.Read.ToCurrentPlatform();
            memory.ChangeProtectionRaw(alloc.Address + 1, 0, readOnly);
            Assert.Equal(before, GetProtection(alloc.Address));

            Assert.Throws<MemoryPermissionException>(() => memory.ChangeProtectionRaw(alloc.Address + 1, -1, readOnly));
            Assert.Equal(before, GetProtection(alloc.Address));
        }
        finally
        {
            memory.Free(alloc);
        }
    }

    [Fact]
    public void ChangeProtectionDisposable_FirstPartUnmapped_StillRestoresLaterParts()
    {
        if (!Polyfills.IsLinux())
            return;

        MemoryApi memory = MemoryApi.Instance;
        MemoryAllocation alloc = memory.Allocate((nuint)(PageSize * 2));
        var second = alloc.Address + (nuint)PageSize;
        try
        {
            // First page keeps the read/write/execute it was allocated with, so restoring it can't hurt
            // whatever else gets mapped at that address once it is unmapped.
            memory.ChangeProtection(second, PageSize, MemoryProtection.Read);
            DisposableMemoryProtection<MemoryApi> protection = memory.ChangeProtectionDisposable(alloc.Address,
                PageSize * 2, MemoryProtection.Read | MemoryProtection.Write);

            Assert.Equal(0, Posix.munmap(alloc.Address, (nuint)PageSize));
            Assert.Throws<MemoryPermissionException>(() => protection.Dispose());
            Assert.Equal(MemoryProtection.Read, GetProtection(second));
        }
        finally
        {
            Posix.munmap(second, (nuint)PageSize);
        }
    }

    [Fact]
    public void SafeWrite_ConcurrentWritesToReadOnlyPage_DoNotFault()
    {
        if (!CanCheckProtection())
            return;

        MemoryApi memory = MemoryApi.Instance;
        MemoryAllocation alloc = memory.Allocate((nuint)PageSize);
        try
        {
            memory.ChangeProtection(alloc.Address, PageSize, MemoryProtection.Read);

            // Before writes were serialized, one thread restoring read-only protection while another was still
            // copying crashed the process with an access violation.
            var threads = new System.Threading.Thread[4];
            for (var x = 0; x < threads.Length; x++)
            {
                var value = (byte)(x + 1);
                threads[x] = new System.Threading.Thread(() =>
                {
                    var data = new byte[64];
                    data.AsSpan().Fill(value);
                    for (var y = 0; y < 2000; y++)
                        memory.SafeWrite(alloc.Address + (nuint)(value * 64), data);
                });
            }

            foreach (var thread in threads)
                thread.Start();
            foreach (var thread in threads)
                thread.Join();

            Assert.Equal(MemoryProtection.Read, GetProtection(alloc.Address));
            for (var x = 0; x < threads.Length; x++)
                Assert.Equal((byte)(x + 1), *(byte*)(alloc.Address + (nuint)((x + 1) * 64)));
        }
        finally
        {
            memory.Free(alloc);
        }
    }

    [Fact]
    public void SafeWrite_ConcurrentWritesWithoutProtectionLookup_DoNotFault()
    {
        if (!CanCheckProtection())
            return;

        // A source other than Memory/ExternalMemory has no protection lookup, so SafeWrite changes and restores
        // protection through ChangeProtectionDisposable. Before that path was serialized too, one thread could
        // restore read-only protection while another was still copying (crashing the process), or record the
        // other thread's temporary read/write/execute as the original and leave the page writable.
        var memory = new ForwardingMemory();
        MemoryAllocation alloc = MemoryApi.Instance.Allocate((nuint)PageSize);
        try
        {
            MemoryApi.Instance.ChangeProtection(alloc.Address, PageSize, MemoryProtection.Read);

            var threads = new System.Threading.Thread[4];
            for (var x = 0; x < threads.Length; x++)
            {
                var value = (byte)(x + 1);
                threads[x] = new System.Threading.Thread(() =>
                {
                    var data = new byte[64];
                    data.AsSpan().Fill(value);
                    for (var y = 0; y < 2000; y++)
                        memory.SafeWrite(alloc.Address + (nuint)(value * 64), data);
                });
            }

            foreach (var thread in threads)
                thread.Start();
            foreach (var thread in threads)
                thread.Join();

            Assert.Equal(MemoryProtection.Read, GetProtection(alloc.Address));
            for (var x = 0; x < threads.Length; x++)
                Assert.Equal((byte)(x + 1), *(byte*)(alloc.Address + (nuint)((x + 1) * 64)));
        }
        finally
        {
            MemoryApi.Instance.Free(alloc);
        }
    }

    [Fact]
    public void LinuxRegionLookup_IoctlAndTextParser_Agree()
    {
        if (!Polyfills.IsLinux())
            return;

        MemoryApi memory = MemoryApi.Instance;
        MemoryAllocation alloc = memory.Allocate((nuint)(PageSize * 3));
        var wasUnavailable = MemoryRegions.ProcmapQueryUnavailable;
        try
        {
            memory.ChangeProtection(alloc.Address, PageSize, MemoryProtection.Read);
            memory.ChangeProtection(alloc.Address + (nuint)PageSize, PageSize, MemoryProtection.ReadWriteExecute);
            memory.ChangeProtection(alloc.Address + (nuint)(PageSize * 2), PageSize,
                MemoryProtection.Read | MemoryProtection.Write);

            // Call the ioctl backend directly: Query would quietly fall back to the text parser if the
            // request were broken, and the comparison below would then compare the parser with itself.
            Span<MemoryRegion> fromIoctl = stackalloc MemoryRegion[MemoryRegions.MaxRegions];
            Span<MemoryRegion> fromText = stackalloc MemoryRegion[MemoryRegions.MaxRegions];
            var ioctlCount = MemoryRegions.QueryLinuxIoctl(alloc.Address, alloc.Address + (nuint)(PageSize * 3),
                fromIoctl);

            // Whether the kernel has the ioctl is decided by a probe of our own, not by the kernel version:
            // distributions backport PROCMAP_QUERY to older kernels.
            var kernelHasIoctl = KernelHasProcmapQuery();
            if (kernelHasIoctl == false)
            {
                Assert.Equal(MemoryRegions.UseTextParser, ioctlCount);
                return;
            }

            if (kernelHasIoctl == null)
                return; // The probe was inconclusive (e.g. ioctl blocked by a sandbox); nothing to compare.

            Assert.True(ioctlCount != MemoryRegions.UseTextParser,
                $"PROCMAP_QUERY fell back to the text parser on kernel {Environment.OSVersion.Version}, which has the ioctl.");

            MemoryRegions.ProcmapQueryUnavailable = true;
            var textCount = MemoryRegions.Query(0, alloc.Address + 1, PageSize * 3 - 2, fromText);

            Assert.Equal(3, textCount);
            Assert.Equal(textCount, ioctlCount);
            for (var x = 0; x < textCount; x++)
            {
                Assert.Equal(fromText[x].Start, fromIoctl[x].Start);
                Assert.Equal(fromText[x].End, fromIoctl[x].End);
                Assert.Equal(fromText[x].Protection, fromIoctl[x].Protection);
            }

            Assert.Equal(alloc.Address, fromText[0].Start);
            Assert.Equal((nuint)UnixMemoryProtection.PROT_READ, fromText[0].Protection);
            Assert.Equal(alloc.Address + (nuint)(PageSize * 3), fromText[2].End);
        }
        finally
        {
            MemoryRegions.ProcmapQueryUnavailable = wasUnavailable;
            memory.Free(alloc);
        }
    }

    // Asks the kernel directly whether /proc/self/maps knows PROCMAP_QUERY, independently of MemoryRegions.
    // A kernel without it fails any ioctl there with ENOTTY; one with it (Linux 6.11+, or a backport) rejects a
    // request whose size field is 0 with EINVAL. Returns null for any other result.
    private static bool? KernelHasProcmapQuery()
    {
        const int enotty = 25;
        const int einval = 22;

        // _IOWR('f', 17, struct procmap_query) from include/uapi/linux/fs.h; the struct is 104 bytes.
        var procmapQuery = (nuint)((3u << 30) | (104u << 16) | ((uint)'f' << 8) | 17u);
        var path = stackalloc byte[] { (byte)'/', (byte)'p', (byte)'r', (byte)'o', (byte)'c', (byte)'/', (byte)'s',
            (byte)'e', (byte)'l', (byte)'f', (byte)'/', (byte)'m', (byte)'a', (byte)'p', (byte)'s', 0 };
        var fd = Posix.open(path, 0);
        Assert.True(fd >= 0, "Could not open /proc/self/maps.");
        try
        {
            var argument = new byte[104];
            fixed (byte* argumentPtr = argument)
            {
                if (Posix.ioctl(fd, procmapQuery, argumentPtr) == 0)
                    return null;
            }

            var error = Marshal.GetLastWin32Error();
            bool? result = error switch
            {
                enotty => false,
                einval => true,
                _ => null
            };

            // Mainline kernels have had it since 6.11, so there ENOTTY means the probe itself is wrong.
            if (result == false)
                Assert.True(Environment.OSVersion.Version < new Version(6, 11),
                    $"The PROCMAP_QUERY probe got ENOTTY on kernel {Environment.OSVersion.Version}.");

            return result;
        }
        finally
        {
            Posix.close(fd);
        }
    }

    // Even pages read-only, odd pages read/write, so no two neighbouring pages share a protection.
    private static void SetAlternatingProtection(MemoryApi memory, nuint address, int pages)
    {
        for (var x = 0; x < pages; x++)
            memory.ChangeProtection(address + (nuint)(PageSize * x), PageSize,
                x % 2 == 0 ? MemoryProtection.Read : MemoryProtection.Read | MemoryProtection.Write);
    }

    private static void AssertAlternatingProtection(nuint address, int pages)
    {
        for (var x = 0; x < pages; x++)
            Assert.Equal(x % 2 == 0 ? MemoryProtection.Read : MemoryProtection.Read | MemoryProtection.Write,
                GetProtection(address + (nuint)(PageSize * x)));
    }

    private static bool CanCheckProtection() => Polyfills.IsWindows() || Polyfills.IsLinux();

    // A memory source that ProtectedAccess has no protection lookup for, forwarding everything to Memory.
    private struct ForwardingMemory : ICanReadWriteMemory, ICanChangeMemoryProtection
    {
        public nuint ChangeProtectionRaw(nuint memoryAddress, int size, nuint newProtection)
            => MemoryApi.Instance.ChangeProtectionRaw(memoryAddress, size, newProtection);

        public void ReadRef<T>(nuint offset, ref T value) where T : unmanaged
            => MemoryApi.Instance.ReadRef(offset, ref value);

        public void ReadWithMarshalling<T>(nuint offset, [DisallowNull] ref T value)
            => MemoryApi.Instance.ReadWithMarshalling(offset, ref value);

        public void ReadRaw(nuint offset, Span<byte> value) => MemoryApi.Instance.ReadRaw(offset, value);

        public void Write<T>(nuint offset, in T item) where T : unmanaged => MemoryApi.Instance.Write(offset, item);

        public void WriteWithMarshalling<T>(nuint offset, [DisallowNull] in T item)
            => MemoryApi.Instance.WriteWithMarshalling(offset, item);

        public void WriteRaw(nuint offset, Span<byte> data) => MemoryApi.Instance.WriteRaw(offset, data);

        public TData Read<TData>(nuint offset) where TData : unmanaged => MemoryApi.Instance.Read<TData>(offset);

        public void Read<TData>(nuint offset, out TData value) where TData : unmanaged
            => MemoryApi.Instance.Read(offset, out value);

        public void ReadWithMarshallingOutParameter<TData>(nuint offset, out TData? value) where TData : new()
            => MemoryApi.Instance.ReadWithMarshallingOutParameter(offset, out value);

        public TData ReadWithMarshalling<TData>(nuint offset) where TData : new()
            => MemoryApi.Instance.ReadWithMarshalling<TData>(offset);

        public byte[] ReadRaw(nuint offset, int length) => MemoryApi.Instance.ReadRaw(offset, length);
    }

    // Reads the current protection straight from the OS, independently of the code under test.
    private static MemoryProtection GetProtection(nuint address)
    {
        if (Polyfills.IsWindows())
        {
            Kernel32.MEMORY_BASIC_INFORMATION info;
            Assert.NotEqual((nuint)0, Kernel32.VirtualQueryEx(new IntPtr(-1), address, &info,
                (nuint)sizeof(Kernel32.MEMORY_BASIC_INFORMATION)));

            return (Kernel32.MEM_PROTECTION)info.Protect switch
            {
                Kernel32.MEM_PROTECTION.PAGE_NOACCESS => 0,
                Kernel32.MEM_PROTECTION.PAGE_READONLY => MemoryProtection.Read,
                Kernel32.MEM_PROTECTION.PAGE_READWRITE => MemoryProtection.Read | MemoryProtection.Write,
                Kernel32.MEM_PROTECTION.PAGE_EXECUTE => MemoryProtection.Execute,
                Kernel32.MEM_PROTECTION.PAGE_EXECUTE_READ => MemoryProtection.Read | MemoryProtection.Execute,
                Kernel32.MEM_PROTECTION.PAGE_EXECUTE_READWRITE => MemoryProtection.ReadWriteExecute,
                _ => throw new InvalidOperationException($"Unexpected protection {info.Protect}")
            };
        }

        foreach (var line in File.ReadAllLines("/proc/self/maps"))
        {
            var dash = line.IndexOf('-');
            var space = line.IndexOf(' ');
            var start = ulong.Parse(line.Substring(0, dash), NumberStyles.HexNumber);
            var end = ulong.Parse(line.Substring(dash + 1, space - dash - 1), NumberStyles.HexNumber);
            if (address < start || address >= end)
                continue;

            MemoryProtection result = 0;
            if (line[space + 1] == 'r')
                result |= MemoryProtection.Read;
            if (line[space + 2] == 'w')
                result |= MemoryProtection.Write;
            if (line[space + 3] == 'x')
                result |= MemoryProtection.Execute;
            return result;
        }

        throw new InvalidOperationException($"Address {address:X} is not mapped.");
    }
}
#pragma warning restore CA1416 // Validate platform compatibility
