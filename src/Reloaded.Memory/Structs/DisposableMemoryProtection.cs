using System.Runtime.ExceptionServices;
using Reloaded.Memory.Interfaces;
using Reloaded.Memory.Utilities;

namespace Reloaded.Memory.Structs;

/// <summary>
///     A memory allocation with a disposable interface.
/// </summary>
/// <typeparam name="TProtector">Type of allocator used to create this allocation.</typeparam>
public readonly struct DisposableMemoryProtection<TProtector> : IDisposable where TProtector : ICanChangeMemoryProtection
{
    /// <summary>
    ///     Memory address where protection is to be disabled.
    /// </summary>
    public nuint MemoryAddress { get; init; }

    /// <summary>
    ///     The original protection set.
    /// </summary>
    public nuint OriginalProtection { get; init; }

    /// <summary>
    ///     The allocator which created this instance.
    /// </summary>
    public TProtector Protector { get; init; }

    /// <summary>
    ///     Size of the memory.
    /// </summary>
    public int Size { get; init; }

    /// <summary>
    ///     Set when the range spanned parts with different original protections; each part is restored separately.
    /// </summary>
    internal MemoryRegion[]? RegionsToRestore { get; init; }

    /// <inheritdoc />
    public void Dispose()
    {
        if (RegionsToRestore == null)
        {
            ProtectedAccess.SetProtection(Protector, MemoryAddress, (nuint)Size, OriginalProtection);
            return;
        }

        // Try every part even if one fails (e.g. it was unmapped meanwhile), then report the first failure.
        Exception? error = null;
        foreach (MemoryRegion region in RegionsToRestore)
        {
            try
            {
                ProtectedAccess.SetProtection(Protector, region.Start, region.Size, region.Protection);
            }
            catch (Exception e)
            {
                error ??= e;
            }
        }

        if (error != null)
            ExceptionDispatchInfo.Capture(error).Throw();
    }
}
