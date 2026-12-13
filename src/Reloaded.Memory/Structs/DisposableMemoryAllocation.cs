using Reloaded.Memory.Exceptions;
using Reloaded.Memory.Interfaces;

namespace Reloaded.Memory.Structs;

/// <summary>
///     A memory allocation with a disposable interface.
/// </summary>
/// <typeparam name="TAllocator">Type of allocator used to create this allocation.</typeparam>
public readonly struct DisposableMemoryAllocation<TAllocator> : IDisposable where TAllocator : ICanAllocateMemory
{
    /// <summary>
    ///     The memory allocation that's disposable.
    /// </summary>
    public MemoryAllocation Allocation { get; init; }

    /// <summary>
    ///     The allocator which created this instance.
    /// </summary>
    public TAllocator Allocator { get; init; }

    /// <summary>
    ///     Frees the allocation.
    /// </summary>
    /// <exception cref="MemoryAllocationException">The allocator failed to free the memory.</exception>
    public void Dispose()
    {
        if (!Allocator.Free(Allocation))
            ThrowHelpers.ThrowMemoryFreeException(Allocation.Address, Allocation.Length);
    }
}
