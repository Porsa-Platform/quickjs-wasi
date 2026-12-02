using Xunit;

namespace QuickJsWasi.Tests;

/// <summary>
/// Port of upstream <c>test/construction-failures.test.ts</c>,
/// <c>test/function-construction-failures.test.ts</c> and
/// <c>test/promise-construction-failures.test.ts</c> (upstream #58–#61): host construction of
/// guest values throws a <see cref="JSException"/> instead of returning an exception handle,
/// releases partial results, and keeps the VM usable.
/// </summary>
public sealed class ConstructionFailureTests : TestBase
{
    internal static readonly string Oversized = string.Concat(Enumerable.Repeat("abcdefghijklmnopqrstuvwxyz012345", 32_768));
    private const long SmallLimit = 512 * 1024;

    /// <summary>Assert that <paramref name="create"/> throws the guest's out-of-memory error, and dispose it.</summary>
    internal static void AssertOom(Func<object?> create)
    {
        var error = Assert.Throws<JSException>(() =>
        {
            if (create() is IDisposable result) result.Dispose();
        });
        using (error)
        {
            Assert.Equal("InternalError", error.Name);
            Assert.Equal("out of memory", error.Message);
            Assert.False(error.Handle.Disposed);
            using var message = error.Handle.GetProp("message");
            Assert.Equal("out of memory", message.ToManagedString());
        }
    }

    private static void AssertUsable(QuickJs vm)
    {
        using var result = vm.Eval("6 * 7");
        Assert.Equal(42, result.ToNumber());
    }

    private static string GuestString(QuickJs vm, string code)
    {
        using var value = vm.Eval(code);
        return value.ToManagedString();
    }

    public static TheoryData<string> Kinds => new() { "string", "symbol", "ArrayBuffer", "Uint8Array", "Error" };

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task RejectsOversizedValueAndStaysUsable(string kind)
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync(o => o.MemoryLimit = SmallLimit);
        AssertOom(() => kind switch
        {
            "string" => vm.NewString(Oversized),
            "symbol" => vm.NewSymbol(Oversized, isGlobal: true),
            "ArrayBuffer" => vm.NewArrayBuffer(new byte[Oversized.Length]),
            "Uint8Array" => vm.NewUInt8Array(new byte[Oversized.Length]),
            _ => vm.NewError(Oversized),
        });
        AssertUsable(vm);
    }

    [Fact]
    public async Task CleansUpNestedContainersAfterChildAllocationFails()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync(o => o.MemoryLimit = SmallLimit);
        // Warm the native error path before counting retained guest objects.
        AssertOom(() => vm.NewString(Oversized));
        vm.RunGc();
        var before = vm.GetMemoryUsage().ObjCount;

        AssertOom(() => vm.HostToHandle(new Dictionary<string, object?>
        {
            ["rows"] = new object?[] { new Dictionary<string, object?> { ["ok"] = true }, new Dictionary<string, object?> { ["text"] = Oversized } },
        }));
        vm.RunGc();
        Assert.Equal(before, vm.GetMemoryUsage().ObjCount);

        using var intact = vm.HostToHandle(new Dictionary<string, object?> { ["rows"] = new object?[] { false, null, true }, ["text"] = "intact" });
        var dumped = Assert.IsType<Dictionary<string, object?>>(vm.Dump(intact));
        Assert.Equal(new object?[] { false, null, true }, dumped["rows"]);
        Assert.Equal("intact", dumped["text"]);
    }

    [Fact]
    public async Task KeepsExceptionAliveAcrossScopeUnwinding()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync(o => o.MemoryLimit = SmallLimit);
        AssertOom(() => vm.WithScope(_ => vm.NewString(Oversized)));
    }

    private sealed class ThrowingGetter
    {
        public bool Ok => true;
        public int Value => throw new InvalidOperationException("host getter failed");
    }

    [Fact]
    public async Task ReleasesPartiallyBuiltContainersWhenHostGetterThrows()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync(o => o.MemoryLimit = SmallLimit);
        vm.RunGc();
        var before = vm.GetMemoryUsage().ObjCount;
        var error = Assert.ThrowsAny<Exception>(() => vm.HostToHandle(new object[] { new Dictionary<string, object?> { ["ok"] = true }, new ThrowingGetter() }));
        Assert.Equal("host getter failed", (error.InnerException ?? error).Message);
        vm.RunGc();
        Assert.Equal(before, vm.GetMemoryUsage().ObjCount);
    }

    [Theory]
    [InlineData("construction")]
    [InlineData("host error")]
    public async Task CallbackOomPropagatesPastGuestCatchBlocks(string kind)
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync(o => o.MemoryLimit = SmallLimit);
        using var fn = vm.NewHostFunction("fail", (HostFunction)((_, _) => kind == "host error"
            ? throw new InvalidOperationException(Oversized)
            : vm.HostToHandle(new Dictionary<string, object?> { ["nested"] = new object[] { Oversized } })));
        vm.Global.SetProp("fail", fn);

        // Out-of-memory errors are uncatchable in the guest (quickjs-ng 0.18): the catch block is skipped.
        AssertOom(() => vm.Eval("try { fail(); 'completed' } catch (e) { globalThis.caught = true }"));
        Assert.Equal("undefined", GuestString(vm, "typeof caught"));
        AssertOom(() => vm.Eval("fail()"));
        AssertUsable(vm);
    }

    [Fact]
    public async Task PreservesGuestExceptionValueWhenCallbackPropagatesIt()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        vm.Eval("globalThis.failure = { message: 'original', marker: 42 }").Dispose();
        using var fn = vm.NewHostFunction("fail", (_, _) => vm.Eval("throw failure"));
        vm.Global.SetProp("fail", fn);
        using var same = vm.Eval("try { fail() } catch (e) { e === failure && e.marker === 42 }");
        Assert.True(same.ToBoolean());
    }

    [Theory]
    [InlineData("callback")]
    [InlineData("normalize")]
    [InlineData("load")]
    [InlineData("task")]
    public async Task DoesNotConsumeRetainedExceptionForwardedThroughHost(string path)
    {
        if (!HasWasm) return;
        JSException retained = null!;
        using var vm = await CreateVmAsync(o => o.ModuleLoader = new ModuleLoaderOptions
        {
            Normalize = (_, name) => path == "normalize" ? throw retained : name,
            Load = _ => throw retained,
        });
        retained = Assert.Throws<JSException>(() => vm.Eval("globalThis.failure = { message: 'retained', marker: 42 }; throw failure"));
        using var owned = retained;
        using var fn = vm.NewHostFunction("fail", (HostFunction)((_, _) => throw retained));
        vm.Global.SetProp("fail", fn);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (path == "callback")
            {
                using var same = vm.Eval("try { fail() } catch (e) { e === failure && e.marker === 42 }");
                Assert.True(same.ToBoolean());
            }
            else if (path == "task")
            {
                using var pending = vm.HostToHandle(Task.FromException(retained));
                var settled = Assert.IsType<JSPromiseResult.Rejected>(await vm.ResolvePromise(pending));
                using var error = settled.Error;
                Assert.Equal(retained.Handle.Identity, error.Identity);
            }
            else
            {
                using var pending = vm.Eval($$"""
                    (async () => {
                      try { await import('failure-{{attempt}}.js'); return false; }
                      catch (e) { return e === failure && e.marker === 42; }
                    })()
                    """);
                vm.ExecutePendingJobs();
                var settled = Assert.IsType<JSPromiseResult.Fulfilled>(await vm.ResolvePromise(pending));
                using var result = settled.Value;
                Assert.True(result.ToBoolean());
            }

            Assert.False(retained.Handle.Disposed);
            using var marker = retained.Handle.GetProp("marker");
            Assert.Equal(42, marker.ToNumber());
        }
    }

    [Theory]
    [InlineData("fulfillment")]
    [InlineData("rejection")]
    public async Task RejectsGuestPromiseWhenConvertingTaskOutcomeExhaustsLimit(string kind)
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync(o => o.MemoryLimit = SmallLimit);
        var task = kind == "fulfillment"
            ? Task.FromResult<object?>(Oversized)
            : Task.FromException<object?>(new InvalidOperationException(Oversized));
        using var converted = vm.HostToHandle(task);
        Assert.Equal(2, converted.PromiseState);
        var settled = Assert.IsType<JSPromiseResult.Rejected>(await vm.ResolvePromise(converted));
        using var error = settled.Error;
        using var name = error.GetProp("name");
        using var message = error.GetProp("message");
        Assert.Equal("InternalError", name.ToManagedString());
        Assert.Equal("out of memory", message.ToManagedString());
    }

    [Fact]
    public async Task CopiesCachedErrorFieldsWhenForwardedExceptionHandleWasDisposed()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        var retained = Assert.Throws<JSException>(() => vm.Eval("throw new RangeError('retained')"));
        retained.Dispose();
        using var fn = vm.NewHostFunction("fail", (HostFunction)((_, _) => throw retained));
        vm.Global.SetProp("fail", fn);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Assert.Equal("RangeError: retained", GuestString(vm, "try { fail() } catch (e) { e.name + ': ' + e.message }"));
        }

        AssertUsable(vm);
    }

    [Theory]
    [InlineData("normalize")]
    [InlineData("load")]
    public async Task ModuleLoaderErrorConversionOomPropagatesPastGuestCatchBlocks(string phase)
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync(o =>
        {
            o.MemoryLimit = SmallLimit;
            o.ModuleLoader = new ModuleLoaderOptions
            {
                Normalize = (_, name) => phase == "normalize" ? throw new InvalidOperationException(Oversized) : name,
                Load = _ => throw new InvalidOperationException(Oversized),
            };
        });
        using var pending = vm.Eval("""
            (async () => {
              try { await import('failure.js'); return 'completed' }
              catch (e) { globalThis.caught = true; return 'caught' }
            })()
            """);
        // The job fails host-side instead of resuming the async function's catch block.
        AssertOom(() => vm.ExecutePendingJobs());
        Assert.Equal("undefined", GuestString(vm, "typeof caught"));
        AssertUsable(vm);
    }

    [Fact]
    public async Task RejectsArrayConversionWhenInheritedIndexSetterThrows()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        vm.Eval("""
            Object.defineProperty(Array.prototype, '0', {
              configurable: true, set() { throw new RangeError('array setter failed') }
            })
            """).Dispose();
        var error = Assert.Throws<JSException>(() => vm.HostToHandle(new[] { 42 }));
        error.Dispose();
        Assert.Equal("array setter failed", error.Message);

        vm.Eval("delete Array.prototype[0]").Dispose();
        using var array = vm.HostToHandle(new[] { 42 });
        Assert.Equal(new object?[] { 42d }, vm.Dump(array));
    }

    [Theory]
    [InlineData("string")]
    [InlineData("symbol")]
    [InlineData("nul\0key")]
    [InlineData("surrogate\ud800key")]
    public async Task PropagatesFailedPropertyWrites(string key)
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        using var target = vm.Eval("""
            new Proxy({}, {
              set() { throw new RangeError('setter failed') },
              defineProperty() { throw new RangeError('definition failed') }
            })
            """);
        using var symbol = vm.NewSymbol("key", isGlobal: true);
        using var value = vm.NewNumber(42);
        if (key == "symbol")
        {
            Assert.Equal("setter failed", Assert.Throws<JSException>(() => target.SetProp(symbol, value)).Message);
            Assert.Equal("definition failed", Assert.Throws<JSException>(() => target.DefineProp(symbol, value)).Message);
        }
        else
        {
            Assert.Equal("setter failed", Assert.Throws<JSException>(() => target.SetProp(key, value)).Message);
            Assert.Equal("definition failed", Assert.Throws<JSException>(() => target.DefineProp(key, value)).Message);
        }
    }

    // ---- host function and promise construction (upstream #60, #61) ----

    /// <summary>Whether the context has no pending exception (<c>JS_TAG_UNINITIALIZED</c>).</summary>
    private static bool NoPendingException(QuickJs vm)
    {
        using var pending = vm.GetException();
        return vm.Exports.TypeOf(pending.Ptr) == 4;
    }

    [Theory]
    [InlineData("named", "object")]
    [InlineData("named", "null")]
    [InlineData("named", "undefined")]
    [InlineData("ephemeral", "object")]
    [InlineData("ephemeral", "null")]
    [InlineData("ephemeral", "undefined")]
    [InlineData("promise", "object")]
    [InlineData("promise", "null")]
    [InlineData("promise", "undefined")]
    public async Task SuccessfulConstructionPreservesAnEarlierPendingException(string construct, string previousKind)
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        using var previous = previousKind switch
        {
            "object" => vm.NewError("previous"),
            "null" => vm.NullValue.Dup(),
            _ => vm.UndefinedValue.Dup(),
        };
        vm.ThrowIntoGuest(previous);

        JSValueHandle created;
        Deferred? deferred = null;
        if (construct == "promise")
        {
            deferred = vm.NewPromise();
            created = deferred.Handle;
        }
        else
        {
            created = construct == "named" ? vm.NewHostFunction("probe", (_, _) => vm.TrueValue) : vm.NewEphemeralFunction((_, _) => vm.TrueValue);
        }

        using (created)
        {
            using (var pending = vm.GetException())
            {
                if (previousKind == "object") Assert.Equal(previous.Identity, pending.Identity);
                else Assert.True(previousKind == "null" ? pending.IsNull : pending.IsUndefined);
            }

            if (deferred is not null)
            {
                deferred.Resolve(vm.TrueValue);
                Assert.Equal(1, created.PromiseState);
            }
            else
            {
                using var called = vm.CallFunction(created, vm.UndefinedValue);
                Assert.True(called.ToBoolean());
            }
        }

        Assert.True(NoPendingException(vm));
    }

    [Fact]
    public async Task PreservesAnEarlierExceptionWhileSubscribingSettled()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        var deferred = vm.NewPromise();
        using var handle = deferred.Handle;
        using var previous = vm.NewError("previous");
        vm.ThrowIntoGuest(previous);
        var settled = deferred.Settled;
        using (var pending = vm.GetException())
        {
            Assert.Equal(previous.Identity, pending.Identity);
        }

        deferred.Resolve(vm.TrueValue);
        vm.ExecutePendingJobs();
        await settled;
        Assert.False(vm.UnregisterHostCallback("__settle:0"));
    }

    [Fact]
    public async Task NativeSubscriptionExceptionPropagates()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        var error = Assert.Throws<JSException>(() => vm.PromiseThenRaw(vm.UndefinedValue, vm.UndefinedValue, vm.UndefinedValue).Dispose());
        error.Dispose();
        Assert.Equal("TypeError", error.Name);
    }

    [Fact]
    public async Task ResolvePromiseReleasesItsCallbacksAfterSettlement()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        vm.RunGc();
        var before = vm.GetMemoryUsage().ObjCount;
        var deferred = vm.NewPromise();
        using var handle = deferred.Handle;
        var resolved = vm.ResolvePromise(handle);
        deferred.Resolve(vm.TrueValue);
        vm.ExecutePendingJobs();
        var result = Assert.IsType<JSPromiseResult.Fulfilled>(await resolved);
        using (result.Value)
        {
            Assert.True(result.Value.ToBoolean());
        }

        Assert.False(vm.UnregisterHostCallback("__onFulfilled:0"));
        Assert.False(vm.UnregisterHostCallback("__onRejected:0"));
        handle.Dispose();
        vm.RunGc();
        Assert.True(vm.GetMemoryUsage().ObjCount <= before);
    }

    [Fact]
    public async Task DispatchesCallbacksUnderATightLimit()
    {
        if (!HasWasm) return;
        // Name-encoding failure is handled in C (upstream #59); the .NET side only needs
        // ordinary names to keep dispatching under a tight limit.
        using var vm = await CreateVmAsync(o => o.MemoryLimit = 256 * 1024);
        var calls = 0;
        using var fn = vm.NewHostFunction("probe", (_, _) => { calls++; return vm.TrueValue; });
        using var result = vm.CallFunction(fn, vm.UndefinedValue);
        Assert.True(result.ToBoolean());
        Assert.Equal(1, calls);
    }
}
