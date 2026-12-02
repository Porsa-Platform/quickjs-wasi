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
