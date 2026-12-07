using Xunit;

namespace QuickJsWasi.Tests;

/// <summary>
/// Port of upstream <c>test/host-promise-lifecycle.test.ts</c> (#62, #63), adapted to the .NET
/// bridge, which settles host tasks synchronously inside <see cref="QuickJs.ExecutePendingJobs"/>:
/// observers never hang on a disposed VM, resolvers outlive scopes, and failures surface.
/// </summary>
public sealed class HostPromiseLifecycleTests : TestBase
{
    [Fact]
    public async Task DisposalFaultsPendingObservers()
    {
        if (!HasWasm) return;
        var vm = await CreateVmAsync();
        var deferred = vm.NewPromise();
        var resolved = vm.ResolvePromise(deferred.Handle);
        var settled = deferred.Settled;
        vm.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => resolved);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => settled);
    }

    [Fact]
    public async Task IgnoresLateTaskCompletionAfterDisposal()
    {
        if (!HasWasm) return;
        var vm = await CreateVmAsync();
        var source = new TaskCompletionSource<object?>();
        using var guest = vm.HostToHandle(source.Task);
        var outcome = vm.ResolvePromise(guest);
        vm.Dispose();
        source.SetResult(42);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => outcome);
    }

    [Theory]
    [InlineData("deferred")]
    [InlineData("task bridge")]
    public async Task KeepsPrivateResolversAliveAfterScopeExit(string kind)
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        var source = new TaskCompletionSource<object?>();
        Deferred? deferred = null;
        using var guest = vm.WithScope(scope =>
        {
            if (kind == "task bridge") return scope.Escape(vm.HostToHandle(source.Task));
            deferred = vm.NewPromise();
            return scope.Escape(deferred.Handle);
        });

        var result = vm.ResolvePromise(guest);
        if (deferred is not null) deferred.Resolve(vm.TrueValue);
        else source.SetResult(true);
        await vm.ExecutePendingJobsAsync();

        var fulfilled = Assert.IsType<JSPromiseResult.Fulfilled>(await result);
        using var value = fulfilled.Value;
        Assert.True(value.ToBoolean());
    }

    [Theory]
    [InlineData("settled")]
    [InlineData("pending")]
    public async Task TransfersResultOwnershipOutOfASynchronousScope(string kind)
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        var deferred = vm.NewPromise();
        using var guest = deferred.Handle;
        if (kind == "settled") deferred.Resolve(vm.TrueValue);
        var observed = vm.WithScope(_ =>
        {
            var task = vm.ResolvePromise(guest);
            if (kind == "pending")
            {
                deferred.Resolve(vm.TrueValue);
                vm.ExecutePendingJobs();
            }

            return task;
        });

        var fulfilled = Assert.IsType<JSPromiseResult.Fulfilled>(await observed);
        using var value = fulfilled.Value;
        Assert.False(value.Disposed);
        Assert.Equal(true, vm.Dump(value));
    }

    [Fact]
    public async Task InterruptedJobFailsHostSideAndLeavesTheVmUsable()
    {
        if (!HasWasm) return;
        // An uncatchable interrupt fails the job host-side as a JSException (not a wrapped Error).
        var interrupt = false;
        using var vm2 = await CreateVmAsync(o => o.InterruptHandler = () => interrupt);
        using var stop = vm2.NewHostFunction("stop", (_, _) => { interrupt = true; return vm2.UndefinedValue; });
        vm2.Global.SetProp("stop", stop);
        vm2.Eval("globalThis.later = 0; Promise.resolve().then(() => { stop(); for (;;) {} }); Promise.resolve().then(() => { later = 1 })").Dispose();
        var error = Assert.Throws<JSException>(() => vm2.ExecutePendingJobs());
        error.Dispose();
        Assert.Equal("interrupted", error.Message);

        // The VM stays usable and the remaining job is still queued.
        interrupt = false;
        Assert.Equal(1, vm2.ExecutePendingJobs());
        using var later = vm2.Eval("later");
        Assert.Equal(1, later.ToNumber());
    }
}
