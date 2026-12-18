using BenchmarkDotNet.Attributes;
using Reloaded.Memory.Benchmarks.Framework;
using Reloaded.Memory.Enums;
using Reloaded.Memory.Interfaces;
using Reloaded.Memory.Structs;

namespace Reloaded.Memory.Benchmarks.Benchmarks;

/// <summary>
///     SafeRead/SafeWrite of a few bytes, as done when installing a hook: code pages are read+execute,
///     data pages are usually already read+write.
/// </summary>
[MemoryDiagnoser]
[BenchmarkInfo("Memory Safe Read/Write on Protected Pages", "Cost of SafeRead/SafeWrite on code and data pages.",
    Categories.Performance)]
public class MemorySafeReadWriteProtected
{
    private const int PageSize = 4096;

    private MemoryAllocation _code;
    private MemoryAllocation _data;
    private readonly byte[] _buffer = new byte[16];

    [GlobalSetup]
    public void Setup()
    {
        var memory = new Reloaded.Memory.Memory();
        _code = memory.Allocate(PageSize);
        _data = memory.Allocate(PageSize);
        memory.ChangeProtection(_code.Address, PageSize, MemoryProtection.Read | MemoryProtection.Execute);
        memory.ChangeProtection(_data.Address, PageSize, MemoryProtection.Read | MemoryProtection.Write);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        var memory = new Reloaded.Memory.Memory();
        memory.Free(_code);
        memory.Free(_data);
    }

    [Benchmark]
    public void SafeRead_CodePage() => new Reloaded.Memory.Memory().SafeRead(_code.Address, _buffer);

    [Benchmark]
    public void SafeWrite_CodePage() => new Reloaded.Memory.Memory().SafeWrite(_code.Address, _buffer);

    [Benchmark]
    public void SafeWrite_DataPage() => new Reloaded.Memory.Memory().SafeWrite(_data.Address, _buffer);
}
