using Xunit;

namespace QuickJsWasi.Tests;

/// <summary>
/// Port of upstream <c>test/allocated-size.test.ts</c> (#67) and the uncatchable
/// out-of-memory cases of <c>test/limits.test.ts</c> (quickjs-ng 0.18, #65).
/// </summary>
public sealed class AllocatedSizeTests : TestBase
{
    private static void AssertCloseToMallocSize(QuickJs vm)
    {
        var usage = vm.GetMemoryUsage();
        var allocated = vm.GetAllocatedSize();
        Assert.Equal(allocated, usage.AllocatedSize);
        Assert.True(Math.Abs(allocated - usage.MallocSize) < 256 * 1024 + usage.MallocSize * 0.05,
            $"allocated {allocated} vs mallocSize {usage.MallocSize}");
    }

    [Fact]
    public async Task ReportsBaselineOfFreshVm()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        Assert.True(vm.GetAllocatedSize() > 0);
        AssertCloseToMallocSize(vm);
    }

    [Fact]
    public async Task TracksALargeArrayAllocatedAndFreed()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        var baseline = vm.GetAllocatedSize();
        vm.Eval("globalThis.big = []; for (let i = 0; i < 100000; i++) big.push({ i, s: 'item-' + i });").Dispose();
        Assert.True(vm.GetAllocatedSize() - baseline > 5 * 1024 * 1024);
        AssertCloseToMallocSize(vm);

        vm.Eval("globalThis.big = null").Dispose();
        vm.RunGc();
        Assert.True(vm.GetAllocatedSize() < baseline + 64 * 1024);
        AssertCloseToMallocSize(vm);
    }

    [Fact]
    public async Task IsTheValueMemoryLimitIsEnforcedAgainst()
    {
        if (!HasWasm) return;
        const long limit = 8 * 1024 * 1024;
        using var vm = await CreateVmAsync(o => o.MemoryLimit = limit);
        Assert.Throws<JSException>(() => vm.Eval("globalThis.held = []; for (let i = 0; i < 1000; i++) held.push(new Uint8Array(256 * 1024));")).Dispose();
        var allocated = vm.GetAllocatedSize();
        Assert.True(allocated <= limit);
        Assert.True(allocated > limit - 512 * 1024);
    }

    [Fact]
    public async Task SurvivesSnapshotAndRestore()
    {
        if (!HasWasm) return;
        long before;
        Snapshot snapshot;
        using (var vm1 = await CreateVmAsync())
        {
            vm1.Eval("globalThis.data = []; for (let i = 0; i < 50000; i++) data.push({ i, s: 'row-' + i });").Dispose();
            before = vm1.GetAllocatedSize();
            snapshot = vm1.Snapshot();
        }

        using var vm2 = await QuickJs.RestoreAsync(snapshot, new QuickJsOptions { WasmBytes = WasmBytes });
        Assert.Equal(before, vm2.GetAllocatedSize());
        AssertCloseToMallocSize(vm2);
        vm2.Eval("globalThis.more = new Uint8Array(4 * 1024 * 1024)").Dispose();
        Assert.True(vm2.GetAllocatedSize() - before >= 4 * 1024 * 1024);
    }

    [Fact]
    public async Task GrowthMatchesMallocSizeGrowth()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        var baseline = vm.GetAllocatedSize();
        var baselineMalloc = vm.GetMemoryUsage().MallocSize;
        vm.Eval("globalThis.big = []; for (let i = 0; i < 100000; i++) big.push({ i, s: 'item-' + i });").Dispose();
        var grown = vm.GetAllocatedSize() - baseline;
        var grownMalloc = vm.GetMemoryUsage().MallocSize - baselineMalloc;
        Assert.True(Math.Abs(grown - grownMalloc) < grownMalloc * 0.05, $"grew {grown} vs mallocSize {grownMalloc}");
    }

    [Fact]
    public async Task CountsArrayBufferBackingStores()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        var baseline = vm.GetAllocatedSize();
        vm.Eval("globalThis.buf = new Uint8Array(32 * 1024 * 1024)").Dispose();
        Assert.True(vm.GetAllocatedSize() - baseline >= 32 * 1024 * 1024);
        AssertCloseToMallocSize(vm);
    }

    [Fact]
    public async Task RestoredCounterKeepsTrackingFrees()
    {
        if (!HasWasm) return;
        long before;
        Snapshot snapshot;
        using (var vm1 = await CreateVmAsync())
        {
            vm1.Eval("globalThis.data = []; for (let i = 0; i < 50000; i++) data.push({ i, s: 'row-' + i });").Dispose();
            before = vm1.GetAllocatedSize();
            snapshot = vm1.Snapshot();
        }

        using var vm2 = await QuickJs.RestoreAsync(snapshot, new QuickJsOptions { WasmBytes = WasmBytes });
        vm2.Eval("globalThis.more = new Uint8Array(4 * 1024 * 1024)").Dispose();
        vm2.Eval("globalThis.more = null; globalThis.data = null").Dispose();
        vm2.RunGc();
        Assert.True(vm2.GetAllocatedSize() < before);
        AssertCloseToMallocSize(vm2);
    }

    // ---- limits.test.ts / memory-growth.test.ts (uncatchable out-of-memory) ----

    [Fact]
    public async Task BoundsRetainedTypedArrayMemory()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync(o => o.MemoryLimit = 8 * 1024 * 1024);
        ConstructionFailureTests.AssertOom(() => vm.Eval("""
            globalThis.keep = [];
            for (var i = 0; i < 300; i++) {
              var b = new Uint8Array(512 * 1024);
              b[0] = 1;
              keep.push(b);
            }
            """));
        using var count = vm.Eval("keep.length");
        // 8 MiB / 512 KiB buffers: the loop must stop well before 32 pushes.
        Assert.InRange(count.ToNumber(), 1, 31);
    }

    [Fact]
    public async Task OutOfMemoryHasARealErrorEvenWhenCaughtAttemptsAreSkipped()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync(o => o.MemoryLimit = 1024 * 1024);
        ConstructionFailureTests.AssertOom(() => vm.Eval("""
            (() => {
              try {
                const c = [];
                for (;;) c.push({ i: c.length, s: 'x' + c.length });
              } catch (e) {
                globalThis.caught = e === null ? 'NULL' : e.name + ': ' + e.message;
              }
            })()
            """));
        using var caught = vm.Eval("typeof caught");
        Assert.Equal("undefined", caught.ToManagedString());
    }

    [Fact]
    public async Task RestoreAppliesATighterLimit()
    {
        if (!HasWasm) return;
        Snapshot snapshot;
        using (var vm1 = await CreateVmAsync(o => o.MemoryLimit = 64 * 1024 * 1024))
        {
            vm1.Eval("globalThis.x = 1").Dispose();
            snapshot = vm1.Snapshot();
        }

        using var vm2 = await QuickJs.RestoreAsync(snapshot, new QuickJsOptions { WasmBytes = WasmBytes, MemoryLimit = 512 * 1024 });
        using (var x = vm2.Eval("x")) Assert.Equal(1, x.ToNumber());
        ConstructionFailureTests.AssertOom(() => vm2.Eval("""
            var arr = [];
            for (var i = 0; i < 100000; i++) arr.push("x".repeat(1000));
            """));
        using var length = vm2.Eval("arr.length");
        Assert.True(length.ToNumber() < 100000);
    }

    [Fact]
    public async Task LimitedVmStopsAllocatingAndStaysUsable()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync(o => o.MemoryLimit = 512 * 1024);
        var error = Assert.Throws<JSException>(() => vm.Eval("""
            globalThis.arr = [];
            for (var i = 0; i < 100000; i++) arr.push("x".repeat(1000));
            """));
        error.Dispose();
        Assert.Equal("out of memory", error.Message);
        using var sum = vm.Eval("1 + 1");
        Assert.Equal(2, sum.ToNumber());
    }

    [Fact]
    public async Task OutOfMemoryIsUncatchableByGuestCode()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync(o => o.MemoryLimit = 512 * 1024);
        ConstructionFailureTests.AssertOom(() => vm.Eval("""
            try {
              var arr = [];
              for (var i = 0; i < 100000; i++) arr.push("x".repeat(1000));
              "ok";
            } catch (e) {
              globalThis.caught = true;
            }
            """));
        using (var caught = vm.Eval("typeof caught"))
        {
            Assert.Equal("undefined", caught.ToManagedString());
        }

        using var sum = vm.Eval("1 + 2");
        Assert.Equal(3, sum.ToNumber());
    }
}
