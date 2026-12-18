using System.Buffers;
using Reloaded.Memory.Native.Unix;
using Reloaded.Memory.Native.Windows;

namespace Reloaded.Memory.Utilities;

/// <summary>
///     Part of a protected range that shares a single protection value.
/// </summary>
internal struct MemoryRegion
{
    /// <summary>Start of this part of the range.</summary>
    public nuint Start;

    /// <summary>End of this part of the range (exclusive).</summary>
    public nuint End;

    /// <summary>
    ///     Current protection, as a platform specific value
    ///     (<see cref="Kernel32.MEM_PROTECTION" /> or <see cref="UnixMemoryProtection" />).
    /// </summary>
    public nuint Protection;

    public MemoryRegion(nuint start, nuint end, nuint protection)
    {
        Start = start;
        End = end;
        Protection = protection;
    }

    public nuint Size => End - Start;
}

/// <summary>
///     Looks up the current protection of a range of memory, split into parts with one protection each.
/// </summary>
#pragma warning disable CA1416 // This API requires the operating system version to be checked
internal static unsafe class MemoryRegions
{
    /// <summary>
    ///     Number of regions to reserve on the stack; ranges made of more parts than this query again into a larger
    ///     buffer, see <see cref="QueryAll" />.
    /// </summary>
    internal const int MaxRegions = 16;

    /// <summary>
    ///     Returned by <see cref="Query" /> when the range has more parts than the buffer can hold.
    /// </summary>
    internal const int TooManyRegions = -3;

    private const int VmRegionBasicInfo64 = 9;
    private const int VmRegionBasicInfoCount64 = 9;

    // PROCMAP_QUERY: _IOWR('f', 17, struct procmap_query)
    private static readonly nuint ProcmapQueryRequest = (nuint)((3u << 30) | (104u << 16) | (0x66u << 8) | 17u);

    private static uint _machTaskSelf;
    private static bool _machUnavailable;

    /// <summary>
    ///     Set when the kernel lacks PROCMAP_QUERY (before Linux 6.11), or by tests to exercise the text parser.
    /// </summary>
    internal static bool ProcmapQueryUnavailable;

    // /proc/self/maps kept open for PROCMAP_QUERY; opening it costs as much as the query itself.
    private static int _mapsFd = -1;

    /// <summary>
    ///     Splits [<paramref name="address" />, <paramref name="address" /> + <paramref name="size" />)
    ///     into parts that each have one protection, rounded out to whole pages on Unix.
    /// </summary>
    /// <param name="processHandle">Windows process handle; ignored elsewhere, where only the current process is supported.</param>
    /// <param name="address">Start of the range.</param>
    /// <param name="size">Length of the range.</param>
    /// <param name="regions">Receives the parts, in address order.</param>
    /// <returns>
    ///     The number of parts, <see cref="TooManyRegions" /> if the range has more than
    ///     <paramref name="regions" />.Length parts, or -1 if the protection is unknown or any of the range is not
    ///     committed/mapped.
    /// </returns>
    internal static int Query(nint processHandle, nuint address, int size, Span<MemoryRegion> regions)
    {
        if (size <= 0)
            return -1;

        var end = address + (nuint)size;
        if (end < address)
            return -1;

        try
        {
            if (Polyfills.IsWindows())
                return QueryWindows(processHandle, address, end, regions);

            var pageMask = (nuint)Environment.SystemPageSize - 1;
            var start = address & ~pageMask;
            end = (end + pageMask) & ~pageMask;
            if (end == 0)
                return -1;

            if (Polyfills.IsLinux())
            {
                if (!ProcmapQueryUnavailable)
                {
                    var result = QueryLinuxIoctl(start, end, regions);
                    if (result != UseTextParser)
                        return result;
                }

                return QueryLinux(start, end, regions);
            }

            if (Polyfills.IsMacOS())
                return QueryMacOS(start, end, regions);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or EntryPointNotFoundException
                                       or DllNotFoundException)
        {
            // Lookup not available here (e.g. /proc not mounted or a missing export); callers fall back.
            return -1;
        }

        return -1;
    }

    /// <summary>
    ///     Like <see cref="Query" />, but when the range has more parts than <paramref name="buffer" /> holds,
    ///     queries again into larger heap arrays until all parts fit.
    /// </summary>
    /// <param name="processHandle">Windows process handle; ignored elsewhere.</param>
    /// <param name="address">Start of the range.</param>
    /// <param name="size">Length of the range.</param>
    /// <param name="buffer">Initial buffer, usually on the stack.</param>
    /// <param name="regions">Receives every part, in address order; empty if the lookup failed.</param>
    /// <returns>False if the protection is unknown or any of the range is not committed/mapped.</returns>
    internal static bool QueryAll(nint processHandle, nuint address, int size, Span<MemoryRegion> buffer,
        out Span<MemoryRegion> regions)
    {
        while (true)
        {
            var count = Query(processHandle, address, size, buffer);
            if (count > 0)
            {
                regions = buffer.Slice(0, count);
                return true;
            }

            if (count != TooManyRegions)
            {
                regions = default;
                return false;
            }

            // The number of mappings in a process is bounded, so this ends.
            buffer = new MemoryRegion[Math.Max(buffer.Length * 4, MaxRegions)];
        }
    }

    /// <summary>
    ///     Returns the current protection of the page containing <paramref name="address" />, or null if unknown.
    ///     Unix only, current process only.
    /// </summary>
    /// <param name="address">Address to look up.</param>
    internal static nuint? GetUnixProtection(nuint address)
    {
        Span<MemoryRegion> region = stackalloc MemoryRegion[1];
        var count = Query(0, address, 1, region);
        return count == 1 ? region[0].Protection : null;
    }

    /// <summary>
    ///     True if memory with the given platform specific protection can be read.
    /// </summary>
    /// <param name="protection">Platform specific protection value.</param>
    internal static bool IsReadable(nuint protection)
    {
        if (Polyfills.IsWindows())
        {
            const uint readable = (uint)(Kernel32.MEM_PROTECTION.PAGE_READONLY |
                                         Kernel32.MEM_PROTECTION.PAGE_READWRITE |
                                         Kernel32.MEM_PROTECTION.PAGE_WRITECOPY |
                                         Kernel32.MEM_PROTECTION.PAGE_EXECUTE_READ |
                                         Kernel32.MEM_PROTECTION.PAGE_EXECUTE_READWRITE |
                                         Kernel32.MEM_PROTECTION.PAGE_EXECUTE_WRITECOPY);
            return (protection & readable) != 0 && (protection & (uint)Kernel32.MEM_PROTECTION.PAGE_GUARD) == 0;
        }

        return (protection & (nuint)UnixMemoryProtection.PROT_READ) != 0;
    }

    /// <summary>
    ///     True if memory with the given platform specific protection can be written.
    /// </summary>
    /// <param name="protection">Platform specific protection value.</param>
    internal static bool IsWritable(nuint protection)
    {
        if (Polyfills.IsWindows())
        {
            const uint writable = (uint)(Kernel32.MEM_PROTECTION.PAGE_READWRITE |
                                         Kernel32.MEM_PROTECTION.PAGE_WRITECOPY |
                                         Kernel32.MEM_PROTECTION.PAGE_EXECUTE_READWRITE |
                                         Kernel32.MEM_PROTECTION.PAGE_EXECUTE_WRITECOPY);
            return (protection & writable) != 0 && (protection & (uint)Kernel32.MEM_PROTECTION.PAGE_GUARD) == 0;
        }

        // Linux and macOS both allow PROT_WRITE without PROT_READ but do not guarantee it; require both.
        const nuint readWrite = (nuint)(UnixMemoryProtection.PROT_READ | UnixMemoryProtection.PROT_WRITE);
        return (protection & readWrite) == readWrite;
    }

    private static int QueryWindows(nint processHandle, nuint start, nuint end, Span<MemoryRegion> regions)
    {
        var count = 0;
        var cursor = start;
        while (cursor < end)
        {
            if (count == regions.Length)
                return TooManyRegions;

            Kernel32.MEMORY_BASIC_INFORMATION info;
            if (Kernel32.VirtualQueryEx(processHandle, cursor, &info, (nuint)sizeof(Kernel32.MEMORY_BASIC_INFORMATION)) == 0)
                return -1;

            if (info.State != (uint)Kernel32.MEM_ALLOCATION_TYPE.MEM_COMMIT)
                return -1;

            var regionEnd = info.BaseAddress + info.RegionSize;
            if (regionEnd <= cursor)
                return -1;

            var partEnd = regionEnd < end ? regionEnd : end;
            regions[count++] = new MemoryRegion(cursor, partEnd, info.Protect);
            cursor = partEnd;
        }

        return count;
    }

    private static int QueryMacOS(nuint start, nuint end, Span<MemoryRegion> regions)
    {
        if (_machUnavailable)
            return -1;

        if (_machTaskSelf == 0)
        {
            try
            {
                _machTaskSelf = Posix.task_self_trap();
            }
            catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
            {
                _machUnavailable = true;
                return -1;
            }
        }

        var count = 0;
        var cursor = start;
        var info = stackalloc int[VmRegionBasicInfoCount64];
        while (cursor < end)
        {
            if (count == regions.Length)
                return TooManyRegions;

            ulong regionAddress = cursor;
            ulong regionSize = 0;
            uint infoCount = VmRegionBasicInfoCount64;
            uint objectName = 0;
            var result = Posix.mach_vm_region(_machTaskSelf, &regionAddress, &regionSize, VmRegionBasicInfo64, info,
                &infoCount, &objectName);

            // The call returns the next region at or after the address; a later start means a hole.
            if (result != 0 || regionAddress > cursor)
                return -1;

            var regionEnd = (nuint)(regionAddress + regionSize);
            if (regionEnd <= cursor)
                return -1;

            var partEnd = regionEnd < end ? regionEnd : end;

            // info[0] is the current protection; VM_PROT_* bits match PROT_*.
            regions[count++] = new MemoryRegion(cursor, partEnd, (nuint)(info[0] & 7));
            cursor = partEnd;
        }

        return count;
    }

    internal const int UseTextParser = -2;

    // Asks the kernel for each VMA directly; far cheaper than generating and parsing the text of /proc/self/maps.
    internal static int QueryLinuxIoctl(nuint start, nuint end, Span<MemoryRegion> regions)
    {
        const int ebadf = 9;
        const int enotty = 25;
        const int einval = 22;

        var fd = GetMapsFd();
        if (fd < 0)
            return UseTextParser;

        var count = 0;
        var cursor = start;
        while (cursor < end)
        {
            if (count == regions.Length)
                return TooManyRegions;

            // Query flags 0: only the VMA covering the address; fails with ENOENT on a hole.
            var query = new Posix.ProcmapQuery { Size = (ulong)sizeof(Posix.ProcmapQuery), QueryAddr = cursor };
            if (Posix.ioctl(fd, ProcmapQueryRequest, &query) != 0)
            {
                var error = Marshal.GetLastWin32Error();
                if (count != 0)
                    return -1;

                if (error is enotty or einval)
                    ProcmapQueryUnavailable = true;
                else if (error == ebadf)
                    Interlocked.CompareExchange(ref _mapsFd, -1, fd); // Someone closed our descriptor; reopen next time.
                else
                    return -1;

                return UseTextParser;
            }

            var regionEnd = (nuint)query.VmaEnd;
            if ((nuint)query.VmaStart > cursor || regionEnd <= cursor)
                return -1;

            var partEnd = regionEnd < end ? regionEnd : end;

            // PROCMAP_QUERY_VMA_READABLE/WRITABLE/EXECUTABLE match PROT_READ/WRITE/EXEC.
            regions[count++] = new MemoryRegion(cursor, partEnd, (nuint)(query.VmaFlags & 7));
            cursor = partEnd;
        }

        return count;
    }

    private static int GetMapsFd()
    {
        const int oRdOnlyCloExec = 0x80000;

        var fd = Volatile.Read(ref _mapsFd);
        if (fd >= 0)
            return fd;

        var path = stackalloc byte[] { (byte)'/', (byte)'p', (byte)'r', (byte)'o', (byte)'c', (byte)'/', (byte)'s',
            (byte)'e', (byte)'l', (byte)'f', (byte)'/', (byte)'m', (byte)'a', (byte)'p', (byte)'s', 0 };
        fd = Posix.open(path, oRdOnlyCloExec);
        if (fd < 0)
            return -1;

        var existing = Interlocked.CompareExchange(ref _mapsFd, fd, -1);
        if (existing < 0)
            return fd;

        // Another thread opened it first.
        Posix.close(fd);
        return existing;
    }

    private static int QueryLinux(nuint start, nuint end, Span<MemoryRegion> regions)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            using var stream = new FileStream("/proc/self/maps", FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                1, FileOptions.None);

            var count = 0;
            var cursor = start;
            var filled = 0;
            while (true)
            {
                var read = stream.Read(buffer, filled, buffer.Length - filled);
                filled += read;

                var lineStart = 0;
                while (true)
                {
                    var newLine = Array.IndexOf(buffer, (byte)'\n', lineStart, filled - lineStart);
                    var lineEnd = newLine;
                    if (newLine < 0)
                    {
                        // Last line without a trailing newline.
                        if (read != 0 || lineStart == filled)
                            break;

                        lineEnd = filled;
                    }

                    var line = new ReadOnlySpan<byte>(buffer, lineStart, lineEnd - lineStart);
                    lineStart = newLine < 0 ? filled : newLine + 1;

                    if (!TryParseMapsLine(line, out var regionStart, out var regionEnd, out var protection))
                        return -1;

                    if (regionEnd <= cursor)
                        continue;

                    // Lines are sorted by address, so a region starting past the cursor means a hole.
                    if (regionStart > cursor)
                        return -1;

                    if (count == regions.Length)
                        return TooManyRegions;

                    var partEnd = regionEnd < end ? regionEnd : end;
                    regions[count++] = new MemoryRegion(cursor, partEnd, protection);
                    cursor = partEnd;
                    if (cursor >= end)
                        return count;
                }

                if (read == 0)
                    return -1;

                // Keep the unfinished line and read more after it.
                var remaining = filled - lineStart;
                if (remaining == buffer.Length)
                    return -1;

                Buffer.BlockCopy(buffer, lineStart, buffer, 0, remaining);
                filled = remaining;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // Parses "start-end perms ..." from a /proc/self/maps line.
    private static bool TryParseMapsLine(ReadOnlySpan<byte> line, out nuint start, out nuint end, out nuint protection)
    {
        start = 0;
        end = 0;
        protection = 0;

        var index = 0;
        if (!TryParseHex(line, ref index, out start) || index >= line.Length || line[index++] != (byte)'-')
            return false;

        if (!TryParseHex(line, ref index, out end) || index >= line.Length || line[index++] != (byte)' ')
            return false;

        if (index + 3 > line.Length)
            return false;

        if (line[index] == (byte)'r')
            protection |= (nuint)UnixMemoryProtection.PROT_READ;
        if (line[index + 1] == (byte)'w')
            protection |= (nuint)UnixMemoryProtection.PROT_WRITE;
        if (line[index + 2] == (byte)'x')
            protection |= (nuint)UnixMemoryProtection.PROT_EXEC;

        return true;
    }

    private static bool TryParseHex(ReadOnlySpan<byte> line, ref int index, out nuint value)
    {
        value = 0;
        var begin = index;
        while (index < line.Length)
        {
            var c = line[index];
            int digit;
            if (c >= '0' && c <= '9')
                digit = c - '0';
            else if (c >= 'a' && c <= 'f')
                digit = c - 'a' + 10;
            else
                break;

            value = (value << 4) | (nuint)digit;
            index++;
        }

        return index != begin;
    }
}
#pragma warning restore CA1416
