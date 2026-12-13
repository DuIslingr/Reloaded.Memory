using Reloaded.Memory.Interfaces;

namespace Reloaded.Memory.Utilities;

/// <summary>
///     Implementation of ChangeProtectionDisposable for sources whose current page
///     protection can be looked up (<see cref="Memory" /> and, on Windows, <see cref="ExternalMemory" />).
/// </summary>
#pragma warning disable CA1416 // This API requires the operating system version to be checked
internal static unsafe class ProtectedAccess
{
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

        Span<MemoryRegion> regions = stackalloc MemoryRegion[MemoryRegions.MaxRegions];
        var count = MemoryRegions.Query(process, address, size, regions);
        if (count <= 0)
            return false;

        regions = regions.Slice(0, count);
        SetProtection(item, address, size, newProtection);

        originalProtection = regions[0].Protection;
        foreach (MemoryRegion region in regions)
        {
            if (region.Protection == originalProtection)
                continue;

            regionsToRestore = regions.ToArray();
            break;
        }

        return true;
    }

    /// <summary>
    ///     Sets protection without looking up the previous value.
    /// </summary>
    /// <typeparam name="TMemory">Memory source.</typeparam>
    /// <param name="item">Memory source.</param>
    /// <param name="address">Start of the range.</param>
    /// <param name="size">Length of the range.</param>
    /// <param name="protection">Platform specific protection to apply.</param>
    internal static void SetProtection<TMemory>(TMemory item, nuint address, int size, nuint protection)
        where TMemory : ICanChangeMemoryProtection
    {
        if (typeof(TMemory) == typeof(Memory) && !Polyfills.IsWindows())
            Memory.SetProtectionUnix(address, size, protection);
        else
            item.ChangeProtectionRaw(address, size, protection);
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
}
#pragma warning restore CA1416
