using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Reloaded.Memory.Enums;
using Reloaded.Memory.Interfaces;
using Reloaded.Memory.Native.Unix;
using Reloaded.Memory.Structs;

namespace Reloaded.Memory.Utilities;

/// <summary>
///     Implementation of SafeRead/SafeWrite and ChangeProtectionDisposable for sources whose current page
///     protection can be looked up (<see cref="Memory" /> and, on Windows, <see cref="ExternalMemory" />).
/// </summary>
#pragma warning disable CA1416 // This API requires the operating system version to be checked
internal static unsafe class ProtectedAccess
{
    private static int _currentProcessId;

    // Held by SafeRead/SafeWrite from looking up or changing protection until it is restored. Without it, one
    // call could restore a page's protection while another call is still copying to it, because that call
    // either found the page accessible thanks to the first call's temporary change or made the same change
    // itself, and the copy would then fault.
    private static readonly object AccessLock = new();

    /// <summary>
    ///     Reads or writes <paramref name="data" />, changing protection only on the parts of the range that
    ///     lack the needed access, and restoring each of those parts to its own original protection.
    ///     Where the current protection cannot be looked up, the whole range is made read/write/execute for the
    ///     copy and restored with <see cref="CanChangeMemoryProtectionExtensions.ChangeProtectionDisposable{T}" />.
    /// </summary>
    /// <typeparam name="TMemory">Memory source.</typeparam>
    /// <param name="item">Memory source.</param>
    /// <param name="address">Start of the range.</param>
    /// <param name="data">Data to write, or buffer to read into.</param>
    /// <param name="write">True to write, false to read.</param>
    internal static void SafeAccess<TMemory>(TMemory item, nuint address, Span<byte> data, bool write)
        where TMemory : ICanChangeMemoryProtection, ICanReadWriteMemory
    {
        nint process = 0;
        var canLookUp = data.Length != 0 && TryGetProcess(item, out process);

        // Looking up protection on Linux means reading /proc/self/maps, which costs far more than a syscall.
        // process_vm_readv/writev on our own process copy without faulting and fail on pages that lack
        // access, so try that first and only look up protection when it fails.
        if (canLookUp && typeof(TMemory) == typeof(Memory) && Polyfills.IsLinux() && TryCopyLinux(address, data, write))
            return;

        lock (AccessLock)
        {
            if (canLookUp && TryAccessLocked(item, process, address, data, write))
                return;

            // The fallback changes protection too, so it holds the lock as well: another call must not restore
            // the protection this copy depends on.
            using DisposableMemoryProtection<TMemory> permissions =
                item.ChangeProtectionDisposable(address, data.Length, MemoryProtection.ReadWriteExecute);
            Access(item, address, data, write);
        }
    }

    private static bool TryAccessLocked<TMemory>(TMemory item, nint process, nuint address, Span<byte> data,
        bool write)
        where TMemory : ICanChangeMemoryProtection, ICanReadWriteMemory
    {
        Span<MemoryRegion> buffer = stackalloc MemoryRegion[MemoryRegions.MaxRegions];
        if (!MemoryRegions.QueryAll(process, address, data.Length, buffer, out Span<MemoryRegion> regions))
            return false;

        var needsChange = false;
        foreach (MemoryRegion region in regions)
            needsChange |= !HasAccess(region.Protection, write);

        if (!needsChange)
        {
            Access(item, address, data, write);
            return true;
        }

        var readWriteExecute = MemoryProtection.ReadWriteExecute.ToCurrentPlatform();
        var changed = 0;
        Exception? accessError = null;
        try
        {
            for (; changed < regions.Length; changed++)
            {
                MemoryRegion region = regions[changed];
                if (!HasAccess(region.Protection, write))
                    SetProtection(item, region.Start, region.Size, readWriteExecute);
            }

            Access(item, address, data, write);
        }
        catch (Exception e)
        {
            accessError = e;
        }

        // Try every part even if one fails (e.g. it was unmapped meanwhile), so no other part keeps the
        // temporary protection. An error from the access itself takes precedence over one from restoring.
        Exception? restoreError = null;
        for (var x = 0; x < changed; x++)
        {
            MemoryRegion region = regions[x];
            if (HasAccess(region.Protection, write))
                continue;

            try
            {
                SetProtection(item, region.Start, region.Size, region.Protection);
            }
            catch (Exception e)
            {
                restoreError ??= e;
            }
        }

        if (accessError != null)
            ExceptionDispatchInfo.Capture(accessError).Throw();

        if (restoreError != null)
            ExceptionDispatchInfo.Capture(restoreError).Throw();

        return true;
    }

    /// <summary>
    ///     Changes protection of the whole range and records what each part had before, so it can be restored.
    /// </summary>
    /// <typeparam name="TMemory">Memory source.</typeparam>
    /// <param name="item">Memory source.</param>
    /// <param name="address">Start of the range.</param>
    /// <param name="size">Length of the range.</param>
    /// <param name="newProtection">Platform specific protection to apply.</param>
    /// <param name="originalProtection">Protection the first page had before.</param>
    /// <param name="regionsToRestore">Each part's previous protection, or null if all parts had <paramref name="originalProtection" />.</param>
    /// <returns>False if the current protection could not be looked up; nothing was changed.</returns>
    internal static bool TryChangeProtection<TMemory>(TMemory item, nuint address, int size, nuint newProtection,
        out nuint originalProtection, out MemoryRegion[]? regionsToRestore)
        where TMemory : ICanChangeMemoryProtection
    {
        originalProtection = 0;
        regionsToRestore = null;
        if (!TryGetProcess(item, out var process))
            return false;

        Span<MemoryRegion> buffer = stackalloc MemoryRegion[MemoryRegions.MaxRegions];
        if (!MemoryRegions.QueryAll(process, address, size, buffer, out Span<MemoryRegion> regions))
            return false;

        // Record everything needed to restore before changing anything, so a failure here leaves memory untouched.
        var firstProtection = regions[0].Protection;
        MemoryRegion[]? snapshot = null;
        foreach (MemoryRegion region in regions)
        {
            if (region.Protection == firstProtection)
                continue;

            snapshot = regions.ToArray();
            break;
        }

        SetProtection(item, address, (nuint)size, newProtection);
        originalProtection = firstProtection;
        regionsToRestore = snapshot;
        return true;
    }

    /// <summary>
    ///     Sets protection without looking up the previous value.
    /// </summary>
    /// <typeparam name="TMemory">Memory source.</typeparam>
    /// <param name="item">Memory source.</param>
    /// <param name="address">Start of the range.</param>
    /// <param name="size">
    ///     Length of the range. Unix ranges are rounded out to whole pages and can exceed int.MaxValue; other
    ///     ranges are not rounded and fit in an int.
    /// </param>
    /// <param name="protection">Platform specific protection to apply.</param>
    internal static void SetProtection<TMemory>(TMemory item, nuint address, nuint size, nuint protection)
        where TMemory : ICanChangeMemoryProtection
    {
        if (typeof(TMemory) == typeof(Memory) && !Polyfills.IsWindows())
            Memory.SetProtectionUnix(address, size, protection);
        else
            item.ChangeProtectionRaw(address, (int)size, protection);
    }

    private static bool TryGetProcess<TMemory>(TMemory item, out nint process)
    {
        if (typeof(TMemory) == typeof(Memory))
        {
            process = -1; // Windows pseudo handle for the current process.
            return true;
        }

        if (typeof(TMemory) == typeof(ExternalMemory) && Polyfills.IsWindows())
        {
            process = Unsafe.As<TMemory, ExternalMemory>(ref item).ProcessHandle;
            return true;
        }

        process = 0;
        return false;
    }

    private static bool HasAccess(nuint protection, bool write)
        => write ? MemoryRegions.IsWritable(protection) : MemoryRegions.IsReadable(protection);

    private static void Access<TMemory>(TMemory item, nuint address, Span<byte> data, bool write)
        where TMemory : ICanReadWriteMemory
    {
        if (write)
            item.WriteRaw(address, data);
        else
            item.ReadRaw(address, data);
    }

    private static bool TryCopyLinux(nuint address, Span<byte> data, bool write)
    {
        var processId = _currentProcessId;
        if (processId == 0)
        {
#if NET5_0_OR_GREATER
            processId = Environment.ProcessId;
#else
            using (var process = Process.GetCurrentProcess())
                processId = process.Id;
#endif
            _currentProcessId = processId;
        }

        fixed (byte* dataPtr = data)
        {
            return write
                ? Posix.process_vm_writev_k32(processId, address, (nuint)dataPtr, (nuint)data.Length)
                : Posix.process_vm_readv_k32_2(processId, address, (nuint)dataPtr, (nuint)data.Length);
        }
    }
}
#pragma warning restore CA1416
