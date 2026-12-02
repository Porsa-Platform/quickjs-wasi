using Xunit;

namespace QuickJsWasi.Tests;

/// <summary>
/// The upstream tests that inject failures with <c>vi.spyOn</c> (from
/// <c>function-construction-failures</c>, <c>promise-construction-failures</c>,
/// <c>promise-retention</c> and <c>host-promise-lifecycle</c>), ported with
/// <see cref="Interop.NativeExports.Interceptor"/>, which replaces one wasm export call.
/// </summary>
public sealed class FaultInjectionTests : TestBase
{
    private sealed class InjectedFailure(string message) : Exception(message);

    /// <summary>Route every export call of <paramref name="vm"/> through <paramref name="interceptor"/> until disposed.</summary>
    private static IDisposable Intercept(QuickJs vm, Func<string, object[], Func<object[], object?>, object?> interceptor)
    {
        vm.Exports.Interceptor = interceptor;
        return new Restore(vm);
    }

    private sealed class Restore(QuickJs vm) : IDisposable
    {
        public void Dispose() => vm.Exports.Interceptor = null;
    }

    /// <summary>Fail the <paramref name="occurrence"/>-th call of <paramref name="export"/> (1-based) with <paramref name="failure"/>.</summary>
    private static IDisposable FailCall(QuickJs vm, string export, Exception failure, int occurrence = 1)
    {
        var calls = 0;
        return Intercept(vm, (name, args, proceed) =>
            name == export && ++calls == occurrence ? throw failure : proceed(args));
    }

    private static bool NoPendingException(QuickJs vm)
    {
        using var pending = vm.GetException();
        return vm.Exports.TypeOf(pending.Ptr) == 4; // JS_TAG_UNINITIALIZED
    }

    private static long ObjectCountAfterGc(QuickJs vm)
    {
        vm.RunGc();
        return vm.GetMemoryUsage().ObjCount;
    }

    // ---- subscription setup rollback (function-construction-failures.test.ts) ----

    [Fact]
    public async Task SettledRetriesAfterCallbackConstructionFailsThenCaches()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        var deferred = vm.NewPromise();
        using var handle = deferred.Handle;
        var failure = new InjectedFailure("callback construction failed");
        using (FailCall(vm, "qjs_new_host_function", failure))
        {
            Assert.Same(failure, Assert.Throws<InjectedFailure>(() => { _ = deferred.Settled; }));
        }

        Assert.False(vm.UnregisterHostCallback("__settle:0"));
        var settled = deferred.Settled;
        Assert.Same(settled, deferred.Settled);
        deferred.Resolve(vm.TrueValue);
        vm.ExecutePendingJobs();
        await settled;
        Assert.False(vm.UnregisterHostCallback("__settle:1"));
    }

    [Fact]
    public async Task SettledIsNotCachedWhenSubscriptionFails()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        var deferred = vm.NewPromise();
        using var handle = deferred.Handle;
        var failure = new InjectedFailure("subscription failed");
        using (FailCall(vm, "qjs_promise_then", failure))
        {
            Assert.Same(failure, Assert.Throws<InjectedFailure>(() => { _ = deferred.Settled; }));
        }

        Assert.False(vm.UnregisterHostCallback("__settle:0"));
        var settled = deferred.Settled;
        deferred.Reject(vm.FalseValue);
        vm.ExecutePendingJobs();
        await settled;
        Assert.False(vm.UnregisterHostCallback("__settle:1"));
    }

    [Theory]
    [InlineData("second callback")]
    [InlineData("subscription")]
    public async Task ResolvePromiseReleasesPartialSetupAfterFailure(string stage)
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        var deferred = vm.NewPromise();
        using var handle = deferred.Handle;
        var failure = new InjectedFailure("setup boundary failed");
        var before = ObjectCountAfterGc(vm);
        using (stage == "second callback"
                   ? FailCall(vm, "qjs_new_host_function", failure, occurrence: 2)
                   : FailCall(vm, "qjs_promise_then", failure))
        {
            Assert.Same(failure, await Assert.ThrowsAsync<InjectedFailure>(() => vm.ResolvePromise(handle)));
        }

        Assert.False(vm.UnregisterHostCallback("__onFulfilled:0"));
        Assert.False(vm.UnregisterHostCallback("__onRejected:0"));
        Assert.Equal(before, ObjectCountAfterGc(vm));

        var resolved = vm.ResolvePromise(handle);
        deferred.Resolve(vm.TrueValue);
        vm.ExecutePendingJobs();
        var result = Assert.IsType<JSPromiseResult.Fulfilled>(await resolved);
        using var value = result.Value;
        Assert.True(value.ToBoolean());
    }

    // ---- Promise construction ABI ownership (promise-construction-failures.test.ts) ----

    [Theory]
    [InlineData("scratch allocation")]
    [InlineData("native call")]
    public async Task NewPromiseDoesNotPublishResolversAfterInjectedFailure(string stage)
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        var failure = new InjectedFailure("native call failed");
        var mallocs = new List<int>();
        var frees = new List<int>();
        var creates = 0;
        Exception error;
        using (Intercept(vm, (name, args, proceed) =>
               {
                   switch (name)
                   {
                       case "wasm_malloc":
                           var ptr = stage == "scratch allocation" ? 0 : Convert.ToInt32(proceed(args));
                           mallocs.Add(ptr);
                           return ptr;
                       case "wasm_free":
                           frees.Add((int)args[0]);
                           return proceed(args);
                       case "qjs_new_promise":
                           creates++;
                           throw failure;
                       default:
                           return proceed(args);
                   }
               }))
        {
            error = Assert.ThrowsAny<Exception>(() => vm.NewPromise());
        }

        Assert.Single(mallocs);
        if (stage == "scratch allocation")
        {
            Assert.IsType<InvalidOperationException>(error);
            Assert.Equal("Failed to allocate promise output buffer.", error.Message);
            Assert.Equal(0, creates);
            Assert.Empty(frees);
        }
        else
        {
            Assert.Same(failure, error);
            Assert.Equal(1, creates);
            Assert.Equal(new[] { mallocs[0] }, frees);
        }

        var fresh = vm.NewPromise();
        using var handle = fresh.Handle;
        fresh.Resolve(vm.TrueValue);
        Assert.Equal(1, handle.PromiseState);
    }

    // ---- settled deferred ownership (promise-retention.test.ts) ----

    [Theory]
    [InlineData("resolve", "native exception")]
    [InlineData("reject", "native exception")]
    [InlineData("resolve", "host throw")]
    [InlineData("reject", "host throw")]
    [InlineData("resolve", "error shaping")]
    [InlineData("reject", "error shaping")]
    public async Task ReleasesTheOneShotPairAfterResolverFailure(string settle, string stage)
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        using var reason = vm.NewError("resolver failed");
        using var value = vm.NewString("retained input");
        vm.Global.SetProp("reason", reason);
        using var thrower = vm.Eval("() => { throw reason; }");

        var deferred = vm.NewPromise();
        using var source = deferred.Handle;
        var resolve = deferred.ResolveFunction;
        var reject = deferred.RejectFunction;
        var failure = new InjectedFailure("native invocation failed");
        var calls = 0;
        var shapingFailed = false;
        Exception? caught = null;
        using (Intercept(vm, (name, args, proceed) =>
               {
                   if (name == "qjs_call")
                   {
                       calls++;
                       if (stage == "host throw") throw failure;
                       // Invoke the thrower in place of the resolver: a real native exception.
                       return proceed([thrower.Ptr, args[1], args[2], args[3]]);
                   }

                   if (stage == "error shaping" && calls == 1 && !shapingFailed && name is "qjs_get_prop_string")
                   {
                       shapingFailed = true;
                       throw failure;
                   }

                   return proceed(args);
               }))
        {
            try
            {
                if (settle == "resolve") deferred.Resolve(value);
                else deferred.Reject(value);
            }
            catch (Exception ex)
            {
                caught = ex;
            }

            deferred.Resolve(vm.UndefinedValue);
            deferred.Reject(vm.UndefinedValue);
        }

        if (stage == "native exception")
        {
            var js = Assert.IsType<JSException>(caught);
            Assert.Equal(reason.Identity, js.Handle.Identity);
            Assert.Equal("resolver failed", js.Message);
            js.Dispose();
        }
        else
        {
            Assert.Same(failure, caught);
        }

        Assert.Equal(1, calls);
        Assert.True(resolve.Disposed);
        Assert.True(reject.Disposed);
        Assert.Equal(0, source.PromiseState);
        Assert.Equal("retained input", value.ToManagedString());
        Assert.True(NoPendingException(vm));

        var fresh = vm.NewPromise();
        using var handle = fresh.Handle;
        fresh.Resolve(vm.TrueValue);
        Assert.Equal(1, handle.PromiseState);
    }

    // ---- host Promise lifecycle (host-promise-lifecycle.test.ts), .NET bridge ----

    [Fact]
    public async Task JobFailurePreservesTheOriginalExceptionAndPermitsRecovery()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        using var reason = vm.NewError("job failed");
        vm.Eval("Promise.resolve().then(() => {})").Dispose();
        JSException failure;
        using (Intercept(vm, (name, args, proceed) =>
               {
                   if (name != "qjs_execute_pending_job") return proceed(args);
                   vm.Exports.Interceptor = null;
                   vm.ThrowIntoGuest(reason);
                   return -1;
               }))
        {
            failure = Assert.Throws<JSException>(() => vm.ExecutePendingJobs());
        }

        Assert.Equal(reason.Identity, failure.Handle.Identity);
        failure.Dispose();
        vm.ExecutePendingJobs();
        using var ok = vm.Eval("42");
        Assert.Equal(42, ok.ToNumber());
    }

    [Theory]
    [InlineData("resolve")]
    [InlineData("reject")]
    public async Task NativeResolverFailureDuringDeliveryReachesTheCaller(string direction)
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        var source = new TaskCompletionSource<object?>();
        using var reason = vm.NewError("native resolver failed");
        vm.Global.SetProp("reason", reason);
        using var thrower = vm.Eval("() => { throw reason; }");
        using var guest = vm.HostToHandle(source.Task);
        vm.Global.SetProp("bridged", guest);
        var guestCatch = 0;
        using var caughtFn = vm.NewHostFunction("caught", (_, _) => { guestCatch++; return vm.UndefinedValue; });
        vm.Global.SetProp("caught", caughtFn);
        vm.Eval("bridged.catch(caught)").Dispose();
        var observed = vm.ResolvePromise(guest);

        if (direction == "resolve") source.SetResult(true);
        else source.SetException(new InvalidOperationException("host failed"));

        var calls = 0;
        JSException failure;
        using (Intercept(vm, (name, args, proceed) =>
               {
                   if (name != "qjs_call") return proceed(args);
                   calls++;
                   return proceed([thrower.Ptr, args[1], args[2], args[3]]);
               }))
        {
            // The .NET bridge delivers inside ExecutePendingJobs: the failure reaches its caller.
            failure = Assert.Throws<JSException>(() => vm.ExecutePendingJobs());
        }

        Assert.Equal(1, calls);
        Assert.Equal("native resolver failed", failure.Message);
        failure.Dispose();
        Assert.Equal(0, guest.PromiseState);
        Assert.Equal(0, guestCatch);
        Assert.False(observed.IsCompleted);

        // The VM stays usable; the never-settled observer is faulted when the VM is disposed.
        using (var ok = vm.Eval("42")) Assert.Equal(42, ok.ToNumber());
        vm.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => observed);
    }

    [Fact]
    public async Task FailureToConvertAConversionFailureReachesTheCaller()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        var source = new TaskCompletionSource<object?>();
        using var guest = vm.HostToHandle(source.Task);
        var observed = vm.ResolvePromise(guest);
        var failure = new InjectedFailure("error translation failed");
        source.SetException(new InvalidOperationException("cannot convert"));
        using (FailCall(vm, "qjs_new_error", failure, occurrence: 1))
        {
            // The first NewError (the task's exception) fails; translating that failure calls
            // NewError again, which then succeeds and rejects the guest promise.
            vm.ExecutePendingJobs();
        }

        var rejected = Assert.IsType<JSPromiseResult.Rejected>(await observed);
        using var error = rejected.Error;
        using var message = error.GetProp("message");
        Assert.Equal("error translation failed", message.ToManagedString());

        var source2 = new TaskCompletionSource<object?>();
        using var guest2 = vm.HostToHandle(source2.Task);
        source2.SetException(new InvalidOperationException("cannot convert"));
        using (Intercept(vm, (name, args, proceed) => name == "qjs_new_error" ? throw failure : proceed(args)))
        {
            // Both conversions fail: nothing can settle the promise, so the caller sees why.
            Assert.Same(failure, Assert.Throws<InjectedFailure>(() => vm.ExecutePendingJobs()));
        }

        Assert.Equal(0, guest2.PromiseState);
        using var ok = vm.Eval("42");
        Assert.Equal(42, ok.ToNumber());
    }

    private sealed class DisposingResult(QuickJs vm)
    {
        public int Value
        {
            get
            {
                vm.Dispose();
                return 42;
            }
        }
    }

    [Fact]
    public async Task HandlesDisposalReenteredDuringHostValueConversion()
    {
        if (!HasWasm) return;
        var vm = await CreateVmAsync();
        var source = new TaskCompletionSource<object?>();
        var guest = vm.HostToHandle(source.Task);
        var observed = vm.ResolvePromise(guest);
        source.SetResult(new DisposingResult(vm));
        Assert.Throws<ObjectDisposedException>(() => vm.ExecutePendingJobs());
        Assert.True(vm.IsDisposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => observed);
    }

    [Theory]
    [InlineData("object")]
    [InlineData("null")]
    [InlineData("undefined")]
    public async Task SuccessfulSettlementPreservesAnEarlierPendingException(string kind)
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        foreach (var settle in new[] { "resolve", "reject" })
        {
            using var reason = kind switch
            {
                "object" => vm.NewError("previous"),
                "null" => vm.NullValue.Dup(),
                _ => vm.UndefinedValue.Dup(),
            };
            var deferred = vm.NewPromise();
            using var handle = deferred.Handle;
            vm.ThrowIntoGuest(reason);
            if (settle == "resolve") deferred.Resolve(vm.TrueValue);
            else deferred.Reject(vm.TrueValue);

            using var pending = vm.GetException();
            Assert.Equal(vm.Exports.TypeOf(reason.Ptr), vm.Exports.TypeOf(pending.Ptr));
            Assert.Equal(reason.Identity, pending.Identity);
            Assert.Equal(settle == "resolve" ? 1 : 2, handle.PromiseState);
        }
    }
}
