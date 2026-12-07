using Xunit;

namespace QuickJsWasi.Tests;

/// <summary>
/// The upstream tests that restore a prepared snapshot under a tight memory limit, so that
/// a construction fails at a precise allocation (<c>function-construction-failures</c>,
/// <c>promise-construction-failures</c>, <c>callback-name-failures</c>).
///
/// <para>
/// Upstream hard-codes limits measured for the TypeScript host (for example 227185 bytes).
/// The .NET host allocates differently, so these tests search for the limit instead: the
/// largest one at which the construction still fails, i.e. the failure closest to success.
/// </para>
/// </summary>
public sealed class ConstrainedSnapshotTests : TestBase
{
    private const long Ample = 16 * 1024 * 1024;

    private static Task<QuickJs> RestoreAsync(Snapshot snapshot, long memoryLimit)
        => QuickJs.RestoreAsync(snapshot, new QuickJsOptions { WasmBytes = WasmBytes, MemoryLimit = memoryLimit });

    /// <summary>
    /// The largest memory limit, between the snapshot's own usage and <see cref="Ample"/>, at
    /// which <paramref name="construct"/> still throws a <see cref="JSException"/>.
    /// </summary>
    private static async Task<long> FindFailingLimitAsync(Snapshot snapshot, Action<QuickJs> construct)
    {
        long low = await NoHeadroomAsync(snapshot), high = Ample;
        Assert.True(await FailsAtAsync(snapshot, low, construct), "construction must fail with no headroom");
        Assert.False(await FailsAtAsync(snapshot, high, construct), "construction must succeed with ample memory");
        while (high - low > 1)
        {
            var mid = low + (high - low) / 2;
            if (await FailsAtAsync(snapshot, mid, construct)) low = mid;
            else high = mid;
        }

        return low;
    }

    private static async Task<bool> FailsAtAsync(Snapshot snapshot, long limit, Action<QuickJs> construct)
    {
        using var vm = await RestoreAsync(snapshot, limit);
        try
        {
            construct(vm);
            return false;
        }
        catch (JSException error)
        {
            error.Dispose();
            return true;
        }
    }

    /// <summary>The snapshot's own allocation: a limit with no headroom.</summary>
    private static async Task<long> NoHeadroomAsync(Snapshot snapshot)
    {
        using var probe = await RestoreAsync(snapshot, Ample);
        return probe.GetAllocatedSize();
    }

    private sealed record FillerFixture(Snapshot Snapshot, int HolderToken);

    /// <summary>
    /// A snapshot holding an exported object and <paramref name="fillers"/> distinct shapes,
    /// which crowd the small-object arena that a construction allocates from.
    /// </summary>
    private static async Task<FillerFixture> CaptureFillersAsync(int fillers)
    {
        using var seed = await CreateVmAsync(o => o.MemoryLimit = Ample);
        using var holder = seed.Eval("Object.create(Function.prototype)");
        var holderToken = seed.ExportHandle(holder);
        var handles = new List<JSValueHandle>();
        try
        {
            for (var i = 1; i <= fillers; i++)
            {
                var handle = seed.Eval("Object.create(Function.prototype)");
                handle.DefineProp($"filler_{i}", seed.TrueValue);
                handles.Add(handle);
            }

            return new FillerFixture(seed.Snapshot(), holderToken);
        }
        finally
        {
            handles.ForEach(h => h.Dispose());
        }
    }

    private static readonly Dictionary<string, int> MinimalFillers = new();

    /// <summary>
    /// The fewest filler shapes for which <paramref name="construct"/> fails with no headroom.
    /// Upstream measured these counts for the TypeScript host (22, 23). With fewer free arena
    /// slots the latest allocation of a construction fails first, so the smallest failing
    /// count puts the failure as late as possible (property initialization).
    /// </summary>
    private static async Task<int> FindMinimalFillersAsync(string key, Action<QuickJs> construct)
    {
        lock (MinimalFillers)
        {
            if (MinimalFillers.TryGetValue(key, out var cached)) return cached;
        }

        for (var fillers = 0; fillers <= 256; fillers++)
        {
            var fixture = await CaptureFillersAsync(fillers);
            if (await FailsAtAsync(fixture.Snapshot, await NoHeadroomAsync(fixture.Snapshot), construct))
            {
                lock (MinimalFillers) MinimalFillers[key] = fillers;
                return fillers;
            }
        }

        throw new InvalidOperationException($"No filler count makes '{key}' construction fail.");
    }

    private static void AssertFailure(Func<object?> create)
    {
        var error = Assert.Throws<JSException>(() =>
        {
            switch (create())
            {
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
                case Deferred deferred:
                    deferred.Handle.Dispose();
                    break;
            }
        });
        using (error)
        {
            Assert.Equal("InternalError", error.Name);
            Assert.Equal("out of memory", error.Message);
        }
    }

    private static bool NoPendingException(QuickJs vm)
    {
        using var pending = vm.GetException();
        return vm.Exports.TypeOf(pending.Ptr) == 4; // JS_TAG_UNINITIALIZED
    }

    /// <summary>Lift the limit only after the constrained assertions, then check the VM is clean and usable.</summary>
    private static void AssertRecovery(QuickJs vm)
    {
        vm.Exports.SetMemoryLimit((int)Ample);
        Assert.True(NoPendingException(vm));
        using (var result = vm.Eval("6 * 7"))
        {
            Assert.Equal(42, result.ToNumber());
        }

        Assert.True(NoPendingException(vm));
    }

    // ---- host function construction (function-construction-failures.test.ts) ----

    private static readonly string InternedName = new('a', 1024 * 1024);

    private sealed record FunctionFixture(string Name, Snapshot Snapshot, long FailingLimit);

    private static async Task<FunctionFixture> CaptureFunctionAsync(string kind)
    {
        var name = kind == "name" ? InternedName : "";
        void Construct(QuickJs vm) => vm.NewInternalFunction(name, (_, _) => vm.TrueValue).Dispose();

        Snapshot snapshot;
        if (kind == "name")
        {
            using var seed = await CreateVmAsync(o => o.MemoryLimit = Ample);
            // The atom exists, so atom lookup succeeds even when the callback's data string cannot be allocated.
            seed.Global.SetProp(InternedName, seed.TrueValue);
            snapshot = seed.Snapshot();
        }
        else
        {
            // Distinct shapes crowd the arena; an empty name isolates property initialization.
            var fillers = await FindMinimalFillersAsync("function", Construct);
            snapshot = (await CaptureFillersAsync(fillers)).Snapshot;
        }

        return new FunctionFixture(name, snapshot, await FindFailingLimitAsync(snapshot, Construct));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("properties")]
    public async Task FailedFunctionInitializationDoesNotReserveTheName(string kind)
    {
        if (!HasWasm) return;
        var fixture = await CaptureFunctionAsync(kind);
        using var vm = await RestoreAsync(fixture.Snapshot, fixture.FailingLimit);
        var calls = 0;
        AssertFailure(() => vm.NewInternalFunction(fixture.Name, (_, _) => { calls++; return vm.TrueValue; }));
        Assert.False(vm.TryGetHostCallback(fixture.Name, out _));
        Assert.Equal(0, calls);
        AssertRecovery(vm);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("properties")]
    public async Task FailedFunctionInitializationReplacesAnEarlierException(string kind)
    {
        if (!HasWasm) return;
        var fixture = await CaptureFunctionAsync(kind);
        using var vm = await RestoreAsync(fixture.Snapshot, fixture.FailingLimit);
        vm.ThrowIntoGuest(vm.TrueValue);
        AssertFailure(() => vm.NewInternalFunction(fixture.Name, (_, _) => vm.TrueValue));
        Assert.False(vm.TryGetHostCallback(fixture.Name, out _));
        AssertRecovery(vm);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("properties")]
    public async Task FunctionHasCompleteMetadataWithSufficientMemory(string kind)
    {
        if (!HasWasm) return;
        var fixture = await CaptureFunctionAsync(kind);
        using var vm = await RestoreAsync(fixture.Snapshot, Ample);
        var calls = 0;
        using var fn = vm.NewInternalFunction(fixture.Name, (_, _) => { calls++; return vm.TrueValue; });
        foreach (var (key, expected) in new (string, object)[] { ("name", fixture.Name), ("length", 0d) })
        {
            var descriptor = fn.GetOwnPropertyDescriptor(key);
            Assert.NotNull(descriptor);
            using var value = descriptor!.Value;
            Assert.False(descriptor.Writable);
            Assert.False(descriptor.Enumerable);
            Assert.True(descriptor.Configurable);
            Assert.Equal(expected, vm.Dump(value!));
        }

        using var result = vm.CallFunction(fn, vm.UndefinedValue);
        Assert.True(result.ToBoolean());
        Assert.Equal(1, calls);
    }

    // ---- host Promise construction (promise-construction-failures.test.ts) ----

    private sealed record PromiseFixture(Snapshot Snapshot, int HolderToken, long FailingLimit);

    /// <summary>
    /// Upstream's 22/23 filler pair, calibrated for this host: the fewest fillers that make
    /// promise construction fail, plus <paramref name="extraFillers"/> (0 or 1). The holder is
    /// an existing object to make pending later without allocating under the limit.
    /// </summary>
    private static async Task<PromiseFixture> CapturePromiseAsync(int extraFillers)
    {
        static void Construct(QuickJs vm) => vm.NewPromise().Handle.Dispose();
        var fillers = await FindMinimalFillersAsync("promise", Construct) + extraFillers;
        var fixture = await CaptureFillersAsync(fillers);
        return new PromiseFixture(fixture.Snapshot, fixture.HolderToken, await FindFailingLimitAsync(fixture.Snapshot, Construct));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task FailedPromiseConstructionReleasesPartialOwnership(int extraFillers)
    {
        if (!HasWasm) return;
        var fixture = await CapturePromiseAsync(extraFillers);
        using var vm = await RestoreAsync(fixture.Snapshot, fixture.FailingLimit);
        var before = vm.GetMemoryUsage().ObjCount;
        AssertFailure(() => vm.NewPromise());
        vm.RunGc();
        Assert.Equal(before, vm.GetMemoryUsage().ObjCount);
        AssertRecovery(vm);
    }

    [Theory]
    [InlineData(0, "resolve")]
    [InlineData(0, "reject")]
    [InlineData(1, "resolve")]
    [InlineData(1, "reject")]
    public async Task PromiseIsCompleteWithSufficientMemory(int extraFillers, string operation)
    {
        if (!HasWasm) return;
        var fixture = await CapturePromiseAsync(extraFillers);
        using var vm = await RestoreAsync(fixture.Snapshot, Ample);
        var deferred = vm.NewPromise();
        using var handle = deferred.Handle;
        Assert.True(handle.IsPromise);
        Assert.Equal(0, handle.PromiseState);
        Assert.True(NoPendingException(vm));
        vm.MarkPromiseHandled(handle);
        if (operation == "resolve") deferred.Resolve(vm.TrueValue);
        else deferred.Reject(vm.TrueValue);
        Assert.Equal(operation == "resolve" ? 1 : 2, handle.PromiseState);

        var result = await vm.ResolvePromise(handle);
        using var value = result is JSPromiseResult.Fulfilled f ? f.Value : ((JSPromiseResult.Rejected)result).Error;
        Assert.Equal(operation == "resolve", result is JSPromiseResult.Fulfilled);
        Assert.True(value.ToBoolean());
    }

    [Theory]
    [InlineData(0, "object")]
    [InlineData(0, "null")]
    [InlineData(0, "undefined")]
    [InlineData(1, "object")]
    [InlineData(1, "null")]
    [InlineData(1, "undefined")]
    public async Task FailedPromiseConstructionReplacesAnEarlierException(int extraFillers, string kind)
    {
        if (!HasWasm) return;
        var fixture = await CapturePromiseAsync(extraFillers);
        using var vm = await RestoreAsync(fixture.Snapshot, fixture.FailingLimit);
        using var previous = kind switch
        {
            "object" => vm.ImportHandle(fixture.HolderToken),
            "null" => vm.NullValue.Dup(),
            _ => vm.UndefinedValue.Dup(),
        };
        vm.ThrowIntoGuest(previous);
        AssertFailure(() => vm.NewPromise());
        AssertRecovery(vm);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task FailedTaskConversionDoesNotBridgeTheTask(int extraFillers)
    {
        if (!HasWasm) return;
        var fixture = await CapturePromiseAsync(extraFillers);
        using var vm = await RestoreAsync(fixture.Snapshot, fixture.FailingLimit);
        var never = new TaskCompletionSource<object?>();
        AssertFailure(() => vm.HostToHandle(never.Task));
        // Nothing was bridged, so draining does not wait on the never-completing task.
        vm.Exports.SetMemoryLimit((int)Ample);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await vm.ExecutePendingJobsAsync(timeout.Token));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task NativeResolverOutputsAreZeroedOnFailure(int extraFillers)
    {
        if (!HasWasm) return;
        var fixture = await CapturePromiseAsync(extraFillers);
        using var vm = await RestoreAsync(fixture.Snapshot, fixture.FailingLimit);
        var e = vm.Exports;
        var output = e.WasmMalloc(8);
        Assert.NotEqual(0, output);
        try
        {
            Interop.WasmMemoryAccessor.WriteBytes(e.Memory, output, new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF });
            using var result = new JSValueHandle(vm, e.NewPromise(output, output + 4));
            Assert.True(result.IsException);
            Assert.Equal(0, Interop.WasmMemoryAccessor.ReadInt32(e.Memory, output));
            Assert.Equal(0, Interop.WasmMemoryAccessor.ReadInt32(e.Memory, output + 4));
            using var error = vm.GetException();
            using var message = error.GetProp("message");
            Assert.Equal("out of memory", message.ToManagedString());
        }
        finally
        {
            e.WasmFree(output);
        }
    }

    [Fact]
    public async Task NativeResolversHaveCompleteMetadata()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        var deferred = vm.NewPromise();
        using var promise = deferred.Handle;
        foreach (var fn in new[] { deferred.ResolveFunction, deferred.RejectFunction })
        {
            Assert.True(fn.IsFunction);
            using var name = fn.GetProp("name");
            using var length = fn.GetProp("length");
            Assert.Equal("", name.ToManagedString());
            Assert.Equal(1, length.ToNumber());
        }

        deferred.Resolve(vm.TrueValue);
        Assert.Equal(1, promise.PromiseState);
    }

    // ---- callback name encoding (callback-name-failures.test.ts) ----

    private sealed record CallbackFixture(int Token, int AsciiToken, long ConstrainedLimit, Snapshot Snapshot);

    private static async Task<CallbackFixture> CaptureCallbackAsync(string name)
    {
        using var seed = await CreateVmAsync(o => o.MemoryLimit = Ample);
        using var fn = seed.NewHostFunction(name, (_, _) => seed.TrueValue);
        using var ascii = seed.NewHostFunction("ascii", (_, _) => seed.TrueValue);
        var token = seed.ExportHandle(fn);
        var asciiToken = seed.ExportHandle(ascii);
        // Room for the native out-of-memory reserve, but not for the long name's encoding.
        var limit = seed.GetMemoryUsage().MallocSize + 256 * 1024;
        return new CallbackFixture(token, asciiToken, limit, seed.Snapshot());
    }

    public static TheoryData<string> NameCharacters => new() { "é", "雪", "🦊" };

    [Theory]
    [MemberData(nameof(NameCharacters))]
    public async Task DoesNotDispatchAfterNameEncodingFails(string character)
    {
        if (!HasWasm) return;
        var name = string.Concat(Enumerable.Repeat(character, 512 * 1024));
        var fixture = await CaptureCallbackAsync(name);
        using var vm = await RestoreAsync(fixture.Snapshot, fixture.ConstrainedLimit);
        int intended = 0, asciiCalls = 0;
        vm.RegisterHostCallback(name, (_, _) => { intended++; return vm.TrueValue; });
        vm.RegisterHostCallback("ascii", (_, _) => { asciiCalls++; return vm.TrueValue; });
        using var fn = vm.ImportHandle(fixture.Token);
        using var ascii = vm.ImportHandle(fixture.AsciiToken);

        // Both functions predate the limit: no compilation or lookup can fail first.
        using (var ok = vm.CallFunction(ascii, vm.UndefinedValue)) Assert.True(ok.ToBoolean());
        AssertFailure(() => vm.CallFunction(fn, vm.UndefinedValue));
        Assert.Equal((0, 1), (intended, asciiCalls));

        using (var ok = vm.CallFunction(ascii, vm.UndefinedValue)) Assert.True(ok.ToBoolean());
        Assert.Equal((0, 2), (intended, asciiCalls));
    }

    [Theory]
    [MemberData(nameof(NameCharacters))]
    public async Task DispatchesLongNamesWithSufficientMemory(string character)
    {
        if (!HasWasm) return;
        var name = string.Concat(Enumerable.Repeat(character, 512 * 1024));
        var fixture = await CaptureCallbackAsync(name);
        using var vm = await RestoreAsync(fixture.Snapshot, Ample);
        var intended = 0;
        vm.RegisterHostCallback(name, (_, _) => { intended++; return vm.TrueValue; });
        using var fn = vm.ImportHandle(fixture.Token);
        using var result = vm.CallFunction(fn, vm.UndefinedValue);
        Assert.True(result.ToBoolean());
        Assert.Equal(1, intended);
    }

    [Fact]
    public async Task DispatchesAnAsciiNameUnderTheConstrainedLimit()
    {
        if (!HasWasm) return;
        var name = new string('a', 1024);
        var fixture = await CaptureCallbackAsync(name);
        using var vm = await RestoreAsync(fixture.Snapshot, fixture.ConstrainedLimit);
        var calls = 0;
        vm.RegisterHostCallback(name, (_, _) => { calls++; return vm.TrueValue; });
        using var fn = vm.ImportHandle(fixture.Token);
        using var result = vm.CallFunction(fn, vm.UndefinedValue);
        Assert.True(result.ToBoolean());
        Assert.Equal(1, calls);
    }
}
