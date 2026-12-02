using System.Collections.Concurrent;
using System.Numerics;
using System.Text;
using QuickJsWasi.Interop;
using Wasmtime;

namespace QuickJsWasi;

public delegate JSValueHandle HostFunction(JSValueHandle thisValue, IReadOnlyList<JSValueHandle> arguments);
public delegate Task AsyncHostAction(JSValueHandle thisValue, IReadOnlyList<JSValueHandle> arguments);
public delegate Task<object?> AsyncHostFunction(JSValueHandle thisValue, IReadOnlyList<JSValueHandle> arguments);

public sealed class QuickJs : IDisposable
{
    private sealed class UndefinedSentinelType
    {
        public override string ToString() => "undefined";
    }

    private sealed class PendingTaskBridge(Task task, Deferred deferred)
    {
        public Task Task { get; } = task;
        public Deferred Deferred { get; } = deferred;
    }

    // The compiled module and its engine are shared by every VM (CompiledModules): a VM owns only its store and linker.
    private readonly Linker _linker;
    private readonly HostCallDispatcher _hostDispatcher;
    private readonly Dictionary<string, HostFunction> _hostCallbacks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, PendingTaskBridge> _pendingTaskBridges = new();

    /// <summary>IDs of bridged tasks that have completed but not yet been delivered to the guest.</summary>
    private readonly ConcurrentQueue<int> _completedTaskBridges = new();

    /// <summary>Signalled when a bridged task completes; replaced by each waiter of <see cref="ExecutePendingJobsAsync"/>.</summary>
    private TaskCompletionSource _taskBridgeCompleted = NewTaskBridgeSignal();

    private static readonly ConcurrentDictionary<Type, System.Reflection.PropertyInfo?> TaskResultProperties = new();
    private readonly WasiShim _wasi;
    private bool _disposed;
    private int _nextInternalId;
    private int _nextPendingTaskBridgeId;

    /// <summary>
    /// The innermost active <see cref="WithScope{T}"/> batch, if any.
    /// Non-singleton handles register themselves here on construction.
    /// </summary>
    internal HashSet<JSValueHandle>? _activeScope;

    private QuickJs(Store store, Linker linker, WasiShim wasi)
    {
        Store = store;
        _linker = linker;
        _wasi = wasi;
        _hostDispatcher = new HostCallDispatcher(this);
    }

    public static readonly object Undefined = new UndefinedSentinelType();

    internal Store Store { get; }

    internal NativeExports Exports { get; private set; } = null!;

    /// <summary><see cref="Exports"/>, after checking the VM has not been disposed.</summary>
    private NativeExports LiveExports
    {
        get
        {
            ThrowIfDisposed();
            return Exports;
        }
    }

    private Instance? Instance { get; set; }

    public bool IsDisposed => _disposed;

    public JSValueHandle Global { get; private set; } = null!;
    public JSValueHandle UndefinedValue { get; private set; } = null!;
    public JSValueHandle NullValue { get; private set; } = null!;
    public JSValueHandle TrueValue { get; private set; } = null!;
    public JSValueHandle FalseValue { get; private set; } = null!;

    /// <summary>
    /// Version information for the runtime. Always includes <c>"quickjs-wasi"</c> (the
    /// QuickJsWasi package version) and <c>"quickjs"</c> (the QuickJS engine version).
    /// The dictionary is computed once and cached.
    /// </summary>
    public IReadOnlyDictionary<string, string> Versions
    {
        get
        {
            ThrowIfDisposed();
            return _versions ??= new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["quickjs-wasi"] = PackageVersion,
                ["quickjs"] = ReadCString(Exports.GetQuickJsVersion()),
            };
        }
    }

    private IReadOnlyDictionary<string, string>? _versions;

    private static readonly string PackageVersion =
        typeof(QuickJs).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion.Split('+')[0]
        ?? typeof(QuickJs).Assembly.GetName().Version?.ToString(3)
        ?? "0.0.0";

    /// <summary>
    /// Upper bound for <see cref="QuickJsOptions.MaxStackSize"/>, in bytes. The guest's
    /// native WebAssembly stack is 1 MiB; keeping the JS stack limit at half of that leaves
    /// room for frames QuickJS does not account for, so overflow is reported as a catchable
    /// guest <c>RangeError</c> rather than trapping the instance.
    /// </summary>
    public const long MAX_STACK_SIZE = 512 * 1024;

    private static void ValidateOptions(QuickJsOptions options)
    {
        if (options.MaxStackSize is long stackSize && (stackSize < 0 || stackSize > MAX_STACK_SIZE))
        {
            throw new ArgumentOutOfRangeException(
                nameof(QuickJsOptions.MaxStackSize), stackSize, $"MaxStackSize must be an integer between 0 and {MAX_STACK_SIZE}.");
        }
    }

    public static Task<QuickJs> CreateAsync(QuickJsOptions? options = null)
    {
        options ??= new QuickJsOptions();
        ValidateOptions(options);
        var vm = Instantiate(options);
        vm.Exports.Initialize();
        var initResult = options.Intrinsics.HasValue ? vm.Exports.Init2(options.Intrinsics.Value) : vm.Exports.Init();
        if (initResult != 0)
        {
            vm.Dispose();
            throw new InvalidOperationException("Failed to initialize QuickJS runtime.");
        }

        vm.InitializeSingletons();
        vm.ApplyOptions(options);
        return Task.FromResult(vm);
    }

    public static async Task<QuickJs> RestoreAsync(Snapshot snapshot, QuickJsOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        options ??= new QuickJsOptions();
        ValidateOptions(options);
        if (snapshot.Extensions is { Count: > 0 })
        {
            throw new NotSupportedException("Snapshot restore with extensions is not yet supported by the .NET host.");
        }

        var vm = await CreateUninitializedAsync(options).ConfigureAwait(false);
        var currentLength = vm.Exports.Memory.GetSpan<byte>(0).Length;
        if (snapshot.Memory.Length > currentLength)
        {
            var deltaPages = (int)Math.Ceiling((snapshot.Memory.Length - currentLength) / 65536d);
            if (deltaPages > 0)
            {
                vm.Exports.Memory.Grow(deltaPages);
            }
        }

        WasmMemoryAccessor.WriteBytes(vm.Exports.Memory, 0, snapshot.Memory);
        vm.Exports.SetRuntimeAndContext(snapshot.RuntimePtr, snapshot.ContextPtr);
        vm.Exports.StackPointerValue = snapshot.StackPointer;
        vm.InitializeSingletons();
        vm.ApplyOptions(options);
        return vm;
    }

    private static Task<QuickJs> CreateUninitializedAsync(QuickJsOptions options) => Task.FromResult(Instantiate(options));

    /// <summary>A new instance of the shared compiled module (<see cref="CompiledModules"/>) in a store of its own.</summary>
    private static QuickJs Instantiate(QuickJsOptions options)
    {
        var module = CompiledModules.For(options.WasmBytes);
        var store = new Store(CompiledModules.Engine);
        var linker = new Linker(CompiledModules.Engine);
        var vm = new QuickJs(store, linker, new WasiShim());
        vm.DefineImports(options);
        vm.Instance = linker.Instantiate(store, module);
        vm.Exports = new NativeExports(store, vm.Instance);
        return vm;
    }

    internal static byte[]? LoadDefaultWasm()
    {
        var assembly = typeof(QuickJs).Assembly;
        var name = assembly.GetManifestResourceNames()
            .FirstOrDefault(x => x.EndsWith("quickjs.wasm", StringComparison.OrdinalIgnoreCase) || x.EndsWith("quickjs_wasm", StringComparison.OrdinalIgnoreCase));
        if (name is not null)
        {
            using var stream = assembly.GetManifestResourceStream(name);
            if (stream is not null)
            {
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                return ms.ToArray();
            }
        }

        var assemblyDir = Path.GetDirectoryName(assembly.Location);
        if (assemblyDir is not null)
        {
            var file = Path.Combine(assemblyDir, "Resources", "quickjs.wasm");
            if (File.Exists(file))
            {
                return File.ReadAllBytes(file);
            }
        }

        return null;
    }

    private void DefineImports(QuickJsOptions options)
    {
        Memory? memoryAccessor() => Exports?.Memory;

        _linker.Define("env", "host_call",
            Function.FromCallback(Store, (Caller caller, int namePtr, int nameLen, int thisPtr, int argc, int argvPtr)
                => _hostDispatcher.Invoke(caller, namePtr, nameLen, thisPtr, argc, argvPtr)));

        _linker.Define("env", "host_interrupt",
            Function.FromCallback(Store, () => options.InterruptHandler?.Invoke() == true ? 1 : 0));

        _linker.Define("env", "host_promise_rejection",
            Function.FromCallback(Store, (int promisePtr, int reasonPtr, int isHandled) =>
            {
                var handler = options.OnUnhandledRejection;
                if (handler is null)
                {
                    Exports.FreeValue(promisePtr);
                    Exports.FreeValue(reasonPtr);
                    return;
                }

                using var promise = new JSValueHandle(this, promisePtr);
                using var reason = new JSValueHandle(this, reasonPtr);
                handler(promise, reason, isHandled != 0);
            }));

        _linker.Define("env", "host_module_normalize",
            Function.FromCallback(Store, (Caller caller, int baseNamePtr, int namePtr) =>
            {
                var memory = caller.GetMemory("memory") ?? memoryAccessor() ?? throw new InvalidOperationException("WASM memory is not available.");
                var normalize = options.ModuleLoader?.Normalize;
                if (normalize is null)
                {
                    // No normalize handler — return a copy of the specifier unchanged
                    var name = WasmMemoryAccessor.ReadCString(memory, caller, namePtr);
                    return WriteString(name).Ptr;
                }

                var baseName = WasmMemoryAccessor.ReadCString(memory, caller, baseNamePtr);
                var specifier = WasmMemoryAccessor.ReadCString(memory, caller, namePtr);
                try
                {
                    var normalized = normalize(baseName, specifier);
                    return WriteString(normalized).Ptr;
                }
                catch (Exception ex)
                {
                    return ThrowHostException(ex);
                }
            }));

        _linker.Define("env", "host_module_load",
            Function.FromCallback(Store, (Caller caller, int namePtr, int outLenPtr) =>
            {
                var load = options.ModuleLoader?.Load;
                if (load is null) return 0;

                var memory = caller.GetMemory("memory") ?? memoryAccessor() ?? throw new InvalidOperationException("WASM memory is not available.");
                var name = WasmMemoryAccessor.ReadCString(memory, caller, namePtr);
                try
                {
                    var source = load(name);
                    var written = WriteString(source);
                    WasmMemoryAccessor.WriteInt32(Exports.Memory, outLenPtr, written.Length);
                    return written.Ptr;
                }
                catch (Exception ex)
                {
                    return ThrowHostException(ex);
                }
            }));

        _linker.Define("env", "host_get_timezone_offset",
            Function.FromCallback(Store, (int hi, int lo) => ResolveTimezoneOffset(options.TimezoneOffset, ((long)hi << 32) | (uint)lo)));

        _wasi.Define(_linker, Store, memoryAccessor);
    }

    private static int ResolveTimezoneOffset(TimezoneOffsetOption? option, long epochSeconds)
        => (option ?? TimezoneOffsetOption.Host).ResolveSeconds(epochSeconds);

    private void InitializeSingletons()
    {
        Global = new JSValueHandle(this, Exports.GetGlobal(), ownsValue: true, isSingleton: true);
        UndefinedValue = new JSValueHandle(this, Exports.GetUndefined(), ownsValue: true, isSingleton: true);
        NullValue = new JSValueHandle(this, Exports.GetNull(), ownsValue: true, isSingleton: true);
        TrueValue = new JSValueHandle(this, Exports.GetTrue(), ownsValue: true, isSingleton: true);
        FalseValue = new JSValueHandle(this, Exports.GetFalse(), ownsValue: true, isSingleton: true);
    }

    private void ApplyOptions(QuickJsOptions options)
    {
        if (options.MemoryLimit is long limit)
        {
            Exports.SetMemoryLimit(checked((int)limit));
        }

        if (options.MaxStackSize is long stackSize)
        {
            Exports.SetMaxStackSize(checked((int)stackSize));
        }

        Exports.SetInterruptHandler(options.InterruptHandler is null ? 0 : 1);
        Exports.SetPromiseRejectionHandler(options.OnUnhandledRejection is null ? 0 : 1);
        Exports.SetModuleLoader(options.ModuleLoader is null ? 0 : 1);
    }

    internal bool TryGetHostCallback(string name, out HostFunction callback)
        => _hostCallbacks.TryGetValue(name, out callback!);

    /// <summary>
    /// Re-register a host callback after restoring from a snapshot.
    /// The name must match the name passed to <see cref="NewHostFunction"/> before the snapshot.
    /// Unlike <see cref="NewHostFunction"/>, this method does not create a new WASM function object
    /// and does not throw if a callback with the same name is already registered.
    /// </summary>
    public void RegisterHostCallback(string name, HostFunction callback)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(callback);
        _hostCallbacks[name] = callback;
    }

    /// <summary>
    /// Re-register an async host callback after restoring from a snapshot.
    /// The callback is invoked synchronously by QuickJS but its returned <see cref="Task"/>
    /// or <see cref="Task{TResult}"/> is bridged to a QuickJS promise.
    /// </summary>
    public void RegisterHostCallback(string name, AsyncHostAction callback)
        => RegisterHostCallback(name, WrapAsyncHostAction(callback));

    /// <summary>
    /// Re-register an async host callback after restoring from a snapshot.
    /// The callback is invoked synchronously by QuickJS but its returned <see cref="Task"/>
    /// is bridged to a QuickJS promise.
    /// </summary>
    public void RegisterHostCallback(string name, AsyncHostFunction callback)
        => RegisterHostCallback(name, WrapAsyncHostFunction(callback));

    /// <summary>
    /// Export a handle as an opaque integer token (the raw WASM pointer of its <c>JSValue</c> box).
    /// The token stays valid across VM snapshots and restores as long as the handle itself is alive.
    /// Borrowed handles (host-callback arguments) cannot be exported; call <see cref="JSValueHandle.Dup"/>
    /// on them first to obtain an owned copy.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when the handle is borrowed or disposed.</exception>
    public int ExportHandle(JSValueHandle handle)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(handle);
        if (handle.Vm != this)
            throw new InvalidOperationException("Cannot export a handle that belongs to a different VM.");
        if (handle._isBorrowed)
            throw new InvalidOperationException("Borrowed handles cannot be exported. Call Dup() first to obtain an owned copy.");
        if (handle.Disposed)
            throw new InvalidOperationException("Cannot export a disposed handle.");
        return handle.Ptr;
    }

    /// <summary>
    /// Import a handle from an opaque integer token previously produced by <see cref="ExportHandle"/>.
    /// Returns a new independently-owned handle that duplicates the guest value. The caller is
    /// responsible for disposing the returned handle.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when the token is out of valid range.</exception>
    public JSValueHandle ImportHandle(int token)
    {
        ThrowIfDisposed();
        var memSize = Exports.Memory.GetSpan<byte>(0).Length;
        if (token <= 0 || token >= memSize)
            throw new ArgumentOutOfRangeException(nameof(token), "Token is not a valid handle pointer.");
        var ptr = Exports.DupValue(token);
        return new JSValueHandle(this, ptr);
    }

    internal (int Ptr, int Length) WriteString(string value)
    {
        var bytes = WasmMemoryAccessor.EncodeWtf8(value);
        var ptr = Exports.WasmMalloc(bytes.Length + 1);
        WasmMemoryAccessor.WriteBytes(Exports.Memory, ptr, bytes);
        WasmMemoryAccessor.WriteBytes(Exports.Memory, ptr + bytes.Length, new byte[] { 0 });
        return (ptr, bytes.Length);
    }

    internal string ReadCString(int ptr) => WasmMemoryAccessor.ReadCString(Exports.Memory, ptr);

    internal void ThrowOnNegative(int result)
    {
        if (result < 0)
        {
            throw PendingException();
        }
    }

    /// <summary>
    /// Take the pending guest exception as a <see cref="JSException"/>. Its handle outlives a
    /// <see cref="WithScope{T}"/> that unwinds while propagating it, so the caller can still read it.
    /// </summary>
    internal JSException PendingException()
    {
        var exception = GetException();
        _activeScope?.Remove(exception);
        try
        {
            return new JSException(exception);
        }
        catch
        {
            // Reading the error's fields failed: release the taken guest value with it.
            exception.Dispose();
            throw;
        }
    }

    /// <summary>Throw the pending guest exception if <paramref name="handle"/> is the exception sentinel; otherwise return it.</summary>
    internal JSValueHandle ThrowIfException(JSValueHandle handle)
    {
        if (!handle.IsException)
        {
            return handle;
        }

        handle.Dispose();
        throw PendingException();
    }

    /// <summary>
    /// The guest value to throw for a host failure. A live <see cref="JSException"/> of this VM
    /// forwards its original guest value (duplicated, so the caller's handle stays usable);
    /// anything else, including a <see cref="JSException"/> whose handle was disposed, becomes a
    /// new guest <c>Error</c> built from its cached fields.
    /// </summary>
    internal JSValueHandle ExceptionToHandle(Exception error)
    {
        if (error is JSException js && js.Handle.Vm == this && !js.Handle.Disposed)
        {
            return js.Handle.Dup();
        }

        try
        {
            return NewError(error);
        }
        catch (JSException conversionError) when (conversionError.Handle.Vm == this)
        {
            // Translating the host error can itself exhaust the memory limit. Forward that
            // native exception instead of allocating another Error.
            return conversionError.Handle;
        }
    }

    /// <summary>
    /// Make <paramref name="error"/> the pending guest exception and return the <c>NULL</c> a
    /// host import returns to tell its C caller that it threw.
    /// </summary>
    internal int ThrowHostException(Exception error)
    {
        using var value = ExceptionToHandle(error);
        ThrowIntoGuest(value);
        return 0;
    }

    /// <summary><c>qjs_throw</c> returns a heap-boxed exception sentinel, which is freed here.</summary>
    internal void ThrowIntoGuest(JSValueHandle value) => Exports.FreeValue(Exports.Throw(value.Ptr));

    internal JSValueHandle CallFunctionRaw(JSValueHandle func, JSValueHandle thisValue, params JSValueHandle[] args)
    {
        var argvPtr = 0;
        if (args.Length > 0)
        {
            argvPtr = Exports.WasmMalloc(args.Length * 4);
            for (var i = 0; i < args.Length; i++)
            {
                WasmMemoryAccessor.WriteInt32(Exports.Memory, argvPtr + (i * 4), args[i].Ptr);
            }
        }

        try
        {
            return new JSValueHandle(this, Exports.Call(func.Ptr, thisValue.Ptr, args.Length, argvPtr));
        }
        finally
        {
            if (argvPtr != 0)
            {
                Exports.WasmFree(argvPtr);
            }
        }
    }

    public JSValueHandle Eval(string code, string filename = "<eval>", int flags = 0)
    {
        ThrowIfDisposed();
        var codePtr = WriteString(code);
        var filePtr = WriteString(filename);
        try
        {
            return ThrowIfException(new JSValueHandle(this, Exports.Eval(codePtr.Ptr, codePtr.Length, filePtr.Ptr, flags)));
        }
        finally
        {
            Exports.WasmFree(codePtr.Ptr);
            Exports.WasmFree(filePtr.Ptr);
        }
    }

    public byte[] Compile(string code, string filename = "<compile>", int evalFlags = 0, int writeFlags = 0)
    {
        ThrowIfDisposed();
        var codePtr = WriteString(code);
        var filePtr = WriteString(filename);
        var outLenPtr = Exports.WasmMalloc(4);
        try
        {
            var bufferPtr = Exports.Compile(codePtr.Ptr, codePtr.Length, filePtr.Ptr, evalFlags, writeFlags, outLenPtr);
            if (bufferPtr == 0)
            {
                throw PendingException();
            }

            try
            {
                var length = WasmMemoryAccessor.ReadInt32(Exports.Memory, outLenPtr);
                return WasmMemoryAccessor.ReadBytes(Exports.Memory, bufferPtr, length);
            }
            finally
            {
                Exports.WasmFree(bufferPtr);
            }
        }
        finally
        {
            Exports.WasmFree(codePtr.Ptr);
            Exports.WasmFree(filePtr.Ptr);
            Exports.WasmFree(outLenPtr);
        }
    }

    public JSValueHandle EvalBytecode(byte[] bytecode)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(bytecode);
        var ptr = Exports.WasmMalloc(bytecode.Length);
        try
        {
            WasmMemoryAccessor.WriteBytes(Exports.Memory, ptr, bytecode);
            return ThrowIfException(new JSValueHandle(this, Exports.EvalBytecode(ptr, bytecode.Length)));
        }
        finally
        {
            Exports.WasmFree(ptr);
        }
    }

    public int ExecutePendingJobs()
    {
        ThrowIfDisposed();
        // Full scans (start, and once the job queue is empty) deliver every task already
        // complete at call time even if its completion callback has not run yet; between
        // jobs only the completion queue is drained, so cost is O(in flight + jobs).
        var count = DrainCompletedTaskBridges(scanAll: true);
        while (true)
        {
            count += DrainCompletedTaskBridges(scanAll: false);
            // Converting a task result runs host code, which may have disposed the VM.
            ThrowIfDisposed();
            if (Exports.IsJobPending() == 0)
            {
                var moreCompleted = DrainCompletedTaskBridges(scanAll: true);
                count += moreCompleted;
                if (moreCompleted == 0)
                {
                    break;
                }

                continue;
            }

            var result = Exports.ExecutePendingJob();
            if (result < 0)
            {
                throw PendingException();
            }

            count++;
        }

        return count;
    }

    /// <summary>
    /// Run the microtask queue until it is empty <i>and</i> every task returned by an async
    /// host callback (or passed to <see cref="HostToHandle(Task)"/>) has completed and been
    /// delivered to the guest. Returns the total number of jobs run.
    ///
    /// <para>
    /// <see cref="ExecutePendingJobs"/> only delivers host tasks that have already completed
    /// when it is called. A task that completes a moment later — e.g. an <c>async</c> lambda
    /// whose continuation is still queued on the thread pool — is missed, and nothing resumes
    /// the guest. This method awaits those tasks instead, so guest <c>await</c> chains that
    /// depend on host I/O run to completion.
    /// </para>
    ///
    /// <para>
    /// If a host task never completes, this never returns; pass a
    /// <paramref name="cancellationToken"/> to bound the wait. The VM is not thread-safe:
    /// do not use it from other threads while this call is awaiting.
    /// </para>
    /// </summary>
    /// <exception cref="JSException">A job threw an uncaught guest exception.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<int> ExecutePendingJobsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(QuickJs));

        var count = ExecutePendingJobs();
        while (!_pendingTaskBridges.IsEmpty)
        {
            var signal = Volatile.Read(ref _taskBridgeCompleted);
            if (_completedTaskBridges.IsEmpty)
            {
                // A completion racing this check enqueues first and then signals the
                // current TaskCompletionSource, which is `signal`, so it cannot be missed.
                await signal.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            Interlocked.CompareExchange(ref _taskBridgeCompleted, NewTaskBridgeSignal(), signal);
            if (_disposed) throw new ObjectDisposedException(nameof(QuickJs));
            count += ExecutePendingJobs();
        }

        return count;
    }

    public JSValueHandle GetException() => new(this, LiveExports.GetException());

    public JSValueHandle GetPromiseResult(JSValueHandle promise) => new(this, LiveExports.PromiseResult(promise.Ptr));

    /// <summary>
    /// Resolve a promise handle. Returns a host-side <see cref="Task{T}"/> that resolves
    /// when the QuickJS promise settles.
    ///
    /// <para>
    /// If the handle is not a promise, it is treated as an already-fulfilled value.
    /// </para>
    /// <para>
    /// The returned task resolves to a <see cref="JSPromiseResult.Fulfilled"/> or
    /// <see cref="JSPromiseResult.Rejected"/>. The caller owns the handle inside the result
    /// and must dispose it.
    /// </para>
    /// <para>
    /// The task faults with <see cref="ObjectDisposedException"/> if the VM is disposed
    /// before the promise settles, and with the setup failure if subscribing fails.
    /// The result handle is not tracked by an enclosing <see cref="WithScope{T}"/>.
    /// </para>
    /// <para>
    /// <b>Important:</b> You must call <see cref="ExecutePendingJobs"/> after setting up
    /// any promises to pump the microtask queue. The task will complete only after the
    /// promise has settled.
    /// </para>
    /// </summary>
    public Task<JSPromiseResult> ResolvePromise(JSValueHandle promise)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(promise);

        // A non-promise is an already-fulfilled value.
        var isPromise = promise.IsPromise;
        var state = isPromise ? Exports.PromiseState(promise.Ptr) : 1;
        if (state != 0)
        {
            var value = isPromise ? new JSValueHandle(this, Exports.PromiseResult(promise.Ptr)) : promise.Dup();
            // The caller owns the result, even when it observes it from inside a scope.
            _activeScope?.Remove(value);
            return Task.FromResult<JSPromiseResult>(state == 2 ? new JSPromiseResult.Rejected(value) : new JSPromiseResult.Fulfilled(value));
        }

        // Pending — attach internal .then/.catch callbacks to get notified
        var id = _nextInternalId++;
        var fulfilledName = $"__onFulfilled:{id}";
        var rejectedName = $"__onRejected:{id}";
        void Cleanup()
        {
            _hostCallbacks.Remove(fulfilledName);
            _hostCallbacks.Remove(rejectedName);
        }

        var observer = ObservePromise<JSPromiseResult>(Cleanup, static result =>
            (result is JSPromiseResult.Fulfilled f ? f.Value : ((JSPromiseResult.Rejected)result).Error).Dispose());
        JSValueHandle? onFulfilled = null;
        JSValueHandle? onRejected = null;
        try
        {
            onFulfilled = NewInternalFunction(fulfilledName, (_, args) =>
            {
                observer.Complete(new JSPromiseResult.Fulfilled(DetachedArgument(args)));
                return UndefinedValue;
            });
            onRejected = NewInternalFunction(rejectedName, (_, args) =>
            {
                observer.Complete(new JSPromiseResult.Rejected(DetachedArgument(args)));
                return UndefinedValue;
            });

            // Subscribe via the engine-level primitive: JS_PromiseThen does not consult
            // Promise.prototype.then or Symbol.species, so guest code that patches either
            // cannot intercept the subscription (or run at all during it).
            PromiseThenRaw(promise, onFulfilled, onRejected).Dispose();
        }
        catch (Exception ex)
        {
            // Roll back a partial subscription: no callback stays registered.
            observer.Abandon();
            return Task.FromException<JSPromiseResult>(ex);
        }
        finally
        {
            onFulfilled?.Dispose();
            onRejected?.Dispose();
        }

        return observer.Task;
    }

    /// <summary>An owned copy of a callback's first argument, outside any enclosing scope.</summary>
    private JSValueHandle DetachedArgument(IReadOnlyList<JSValueHandle> args)
    {
        if (args.Count == 0)
        {
            return UndefinedValue;
        }

        var value = args[0].Dup();
        _activeScope?.Remove(value);
        return value;
    }

    /// <summary>
    /// A host task observing a guest promise. The VM cancels every observer still pending
    /// when it is disposed, so awaiting one never hangs on a dead VM.
    /// </summary>
    internal sealed class PromiseObserver<T>
    {
        private readonly QuickJs _vm;
        private readonly TaskCompletionSource<T> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Action _cleanup;
        private readonly Action<T>? _release;

        internal PromiseObserver(QuickJs vm, Action cleanup, Action<T>? release)
        {
            _vm = vm;
            _cleanup = cleanup;
            _release = release;
        }

        public Task<T> Task => _tcs.Task;

        /// <summary>Complete with <paramref name="value"/>; a value arriving after cancellation is released.</summary>
        public void Complete(T value)
        {
            if (!_vm._promiseObservers.Remove(Cancel))
            {
                _release?.Invoke(value);
                return;
            }

            _cleanup();
            _tcs.TrySetResult(value);
        }

        /// <summary>Withdraw an observer whose subscription failed: nothing is published.</summary>
        public void Abandon()
        {
            _vm._promiseObservers.Remove(Cancel);
            _cleanup();
        }

        internal void Cancel(Exception error)
        {
            _cleanup();
            _tcs.TrySetException(error);
        }
    }

    /// <summary>Pending promise observers, cancelled by <see cref="Dispose"/>.</summary>
    private readonly HashSet<Action<Exception>> _promiseObservers = new();

    internal PromiseObserver<T> ObservePromise<T>(Action cleanup, Action<T>? release = null)
    {
        var observer = new PromiseObserver<T>(this, cleanup, release);
        _promiseObservers.Add(observer.Cancel);
        return observer;
    }

    /// <summary>
    /// Subscribe to a promise without executing guest code, via quickjs-ng's
    /// <c>JS_PromiseThen</c> (no <c>Promise.prototype.then</c> lookup, no
    /// <c>Symbol.species</c>). Returns the chained promise; the handler handles are
    /// borrowed, so the caller still owns and disposes them.
    /// </summary>
    /// <exception cref="JSException">Subscription failed (e.g. <paramref name="promise"/> is not a promise).</exception>
    internal JSValueHandle PromiseThenRaw(JSValueHandle promise, JSValueHandle onFulfilled, JSValueHandle onRejected)
        => ThrowIfException(new JSValueHandle(this, Exports.PromiseThen(promise.Ptr, onFulfilled.Ptr, onRejected.Ptr)));

    internal int NextInternalId() => _nextInternalId++;

    internal void UnregisterInternalCallback(string name) => _hostCallbacks.Remove(name);

    /// <summary>
    /// Construct a host function, then register <paramref name="fn"/> under <paramref name="name"/>.
    /// A failed construction throws without registering the callback or reserving the name.
    /// Callers own duplicate-name checks and the registration's lifetime.
    /// </summary>
    internal JSValueHandle NewInternalFunction(string name, HostFunction fn, int argCount = 0)
    {
        var written = WriteString(name);
        try
        {
            var handle = ThrowIfException(new JSValueHandle(this, Exports.NewHostFunction(written.Ptr, written.Length, argCount)));
            _hostCallbacks[name] = fn;
            return handle;
        }
        finally
        {
            Exports.WasmFree(written.Ptr);
        }
    }

    /// <summary>
    /// Mark a promise as handled: an eventual (or already-recorded) rejection will not
    /// be reported to <see cref="QuickJsOptions.OnUnhandledRejection"/>. Useful when the
    /// host observes a rejection through other means (e.g. <see cref="ResolvePromise"/>).
    /// No-op if the handle is not a promise.
    /// </summary>
    public void MarkPromiseHandled(JSValueHandle promise)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(promise);
        Exports.PromiseMarkAsHandled(promise.Ptr);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(QuickJs));
    }

    public JSValueHandle NewString(string value)
    {
        ThrowIfDisposed();
        var written = WriteString(value);
        try
        {
            return ThrowIfException(new JSValueHandle(this, Exports.NewString(written.Ptr, written.Length)));
        }
        finally
        {
            Exports.WasmFree(written.Ptr);
        }
    }

    public JSValueHandle NewNumber(double value) => new(this, LiveExports.NewNumber(value));
    public JSValueHandle NewObject() => ThrowIfException(new JSValueHandle(this, LiveExports.NewObject()));
    public JSValueHandle NewArray() => ThrowIfException(new JSValueHandle(this, LiveExports.NewArray()));

    /// <summary>Create a BigInt from a signed 64-bit integer. Use <see cref="NewBigInt"/> for any size.</summary>
    public JSValueHandle NewBigInt64(long value)
        => ThrowIfException(new JSValueHandle(this, LiveExports.NewBigInt64(unchecked((int)value), unchecked((int)(value >> 32)))));

    /// <summary>
    /// Create a BigInt of any size, exactly. Values outside the signed 64-bit range are
    /// transferred as two's complement bytes, without running guest code.
    /// </summary>
    /// <exception cref="JSException">The value exceeds the engine's BigInt limit (a <c>RangeError</c>).</exception>
    public JSValueHandle NewBigInt(BigInteger value)
    {
        if (value >= long.MinValue && value <= long.MaxValue)
        {
            return NewBigInt64((long)value);
        }

        ThrowIfDisposed();
        // Minimal little-endian two's complement, the layout qjs_new_big_int_bytes expects.
        var bytes = value.ToByteArray();
        var ptr = Exports.WasmMalloc(bytes.Length);
        if (ptr == 0) throw new InvalidOperationException("wasm_malloc failed.");
        try
        {
            WasmMemoryAccessor.WriteBytes(Exports.Memory, ptr, bytes);
            return ThrowIfException(new JSValueHandle(this, Exports.NewBigIntBytes(ptr, bytes.Length)));
        }
        finally
        {
            Exports.WasmFree(ptr);
        }
    }

    public JSValueHandle NewSymbol(string description, bool isGlobal)
    {
        ThrowIfDisposed();
        var written = WriteString(description);
        try
        {
            return ThrowIfException(new JSValueHandle(this, Exports.NewSymbol(written.Ptr, written.Length, isGlobal ? 1 : 0)));
        }
        finally
        {
            Exports.WasmFree(written.Ptr);
        }
    }

    public JSValueHandle NewArrayBuffer(ReadOnlySpan<byte> data)
    {
        ThrowIfDisposed();
        var ptr = WasmMallocChecked(data.Length);
        try
        {
            WasmMemoryAccessor.WriteBytes(Exports.Memory, ptr, data);
            return ThrowIfException(new JSValueHandle(this, Exports.NewArrayBuffer(ptr, data.Length)));
        }
        finally
        {
            Exports.WasmFree(ptr);
        }
    }

    public JSValueHandle NewUInt8Array(ReadOnlySpan<byte> data)
    {
        ThrowIfDisposed();
        var ptr = WasmMallocChecked(data.Length);
        try
        {
            WasmMemoryAccessor.WriteBytes(Exports.Memory, ptr, data);
            return ThrowIfException(new JSValueHandle(this, Exports.NewUInt8Array(ptr, data.Length)));
        }
        finally
        {
            Exports.WasmFree(ptr);
        }
    }

    private int WasmMallocChecked(int size)
    {
        var ptr = Exports.WasmMalloc(size);
        if (ptr == 0 && size > 0) throw new InvalidOperationException("wasm_malloc failed.");
        return ptr;
    }

    /// <exception cref="JSException">Constructing the guest function failed (e.g. out of memory). The name stays unregistered.</exception>
    public JSValueHandle NewHostFunction(string name, HostFunction callback, int argCount = 0)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(callback);
        if (_hostCallbacks.ContainsKey(name))
        {
            throw new InvalidOperationException($"A host callback named '{name}' is already registered.");
        }

        return NewInternalFunction(name, callback, argCount);
    }

    /// <summary>
    /// Create a new QuickJS function backed by an async host callback.
    /// The callback returns immediately with a QuickJS promise, which settles when
    /// the returned task completes.
    /// </summary>
    public JSValueHandle NewHostFunction(string name, AsyncHostAction callback, int argCount = 0)
        => NewHostFunction(name, WrapAsyncHostAction(callback), argCount);

    /// <summary>
    /// Create a new QuickJS function backed by an async host callback.
    /// The callback returns immediately with a QuickJS promise, which settles when
    /// the returned task completes.
    /// </summary>
    public JSValueHandle NewHostFunction(string name, AsyncHostFunction callback, int argCount = 0)
        => NewHostFunction(name, WrapAsyncHostFunction(callback), argCount);

    /// <summary>
    /// Create a guest promise and its resolver pair. Only <see cref="Deferred.Handle"/> is
    /// tracked by an enclosing <see cref="WithScope{T}"/>: the private resolvers outlive the
    /// scope, so the promise can still be settled after it closes.
    /// </summary>
    /// <exception cref="JSException">Constructing the promise failed (e.g. out of memory).</exception>
    public Deferred NewPromise()
    {
        ThrowIfDisposed();
        var outPtr = Exports.WasmMalloc(8);
        if (outPtr == 0) throw new InvalidOperationException("Failed to allocate promise output buffer.");
        JSValueHandle promise;
        int resolvePtr, rejectPtr;
        try
        {
            // A failed construction throws before its resolver outputs are read or owned.
            promise = ThrowIfException(new JSValueHandle(this, Exports.NewPromise(outPtr, outPtr + 4)));
            resolvePtr = WasmMemoryAccessor.ReadInt32(Exports.Memory, outPtr);
            rejectPtr = WasmMemoryAccessor.ReadInt32(Exports.Memory, outPtr + 4);
        }
        finally
        {
            Exports.WasmFree(outPtr);
        }

        var resolve = new JSValueHandle(this, resolvePtr);
        var reject = new JSValueHandle(this, rejectPtr);
        _activeScope?.Remove(resolve);
        _activeScope?.Remove(reject);
        return new Deferred(this, promise, resolve, reject);
    }

    /// <summary>
    /// Create a guest <c>Error</c> from a host exception. <c>name</c> is the .NET type name,
    /// or the guest error name for a <see cref="JSException"/>.
    /// </summary>
    /// <exception cref="JSException">Building the error failed (e.g. out of memory); nothing is leaked.</exception>
    public JSValueHandle NewError(Exception error)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(error);
        var handle = ThrowIfException(new JSValueHandle(this, Exports.NewError()));
        try
        {
            using (var message = NewString(error.Message))
            {
                handle.SetProp("message", message);
            }

            var errorName = error is JSException js ? js.Name : error.GetType().Name;
            if (!string.IsNullOrEmpty(errorName))
            {
                using var name = NewString(errorName);
                handle.SetProp("name", name);
            }

            if (!string.IsNullOrEmpty(error.StackTrace))
            {
                using var stack = NewString(error.StackTrace);
                handle.SetProp("stack", stack);
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public JSValueHandle NewError(string message) => NewError(new Exception(message));

    public JSValueHandle CallFunction(JSValueHandle func, JSValueHandle thisValue, params JSValueHandle[] args)
        => ThrowIfException(CallFunctionRaw(func, thisValue, args));

    /// <summary>
    /// Invoke a QuickJS constructor with <c>new</c>, i.e. <c>new ctor(...args)</c>.
    /// If the constructor throws — including when <paramref name="ctor"/> is not a
    /// constructor — a <see cref="JSException"/> is thrown on the host side.
    ///
    /// This is the counterpart to <see cref="CallFunction"/> for building values
    /// inside the VM from the host, e.g. <c>new Date(iso)</c> on a constructor
    /// captured before any user code ran.
    /// </summary>
    public JSValueHandle Construct(JSValueHandle ctor, params JSValueHandle[] args)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(QuickJs));
        ArgumentNullException.ThrowIfNull(ctor);

        var argvPtr = 0;
        if (args.Length > 0)
        {
            argvPtr = Exports.WasmMalloc(args.Length * 4);
            for (var i = 0; i < args.Length; i++)
            {
                WasmMemoryAccessor.WriteInt32(Exports.Memory, argvPtr + (i * 4), args[i].Ptr);
            }
        }

        try
        {
            return ThrowIfException(new JSValueHandle(this, Exports.CallConstructor(ctor.Ptr, args.Length, argvPtr)));
        }
        finally
        {
            if (argvPtr != 0) Exports.WasmFree(argvPtr);
        }
    }

    /// <summary>
    /// Run <paramref name="fn"/> with a handle scope: every handle created during
    /// the call is disposed when it returns, except those passed to
    /// <see cref="IHandleScope.Escape"/>.
    ///
    /// <para>
    /// This is the bulk alternative to disposing handles individually, for code
    /// that creates many intermediates — walking a large value tree, for example:
    /// </para>
    /// <code>
    /// var name = vm.WithScope(scope =&gt;
    /// {
    ///     var user    = root.GetProp("user");    // freed automatically
    ///     var profile = user.GetProp("profile"); // freed automatically
    ///     return scope.Escape(profile.GetProp("name"));
    /// });
    /// </code>
    ///
    /// <para>
    /// Scopes nest: <see cref="IHandleScope.Escape"/> transfers the handle to the
    /// enclosing scope when there is one, so it is still cleaned up at the outer
    /// boundary.
    /// </para>
    ///
    /// <para>
    /// <paramref name="fn"/> must be synchronous. Handles created after an
    /// <c>await</c> would be outside the scope, because it closes as soon as
    /// <paramref name="fn"/> returns.
    /// </para>
    /// </summary>
    public T WithScope<T>(Func<IHandleScope, T> fn)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(QuickJs));
        ArgumentNullException.ThrowIfNull(fn);

        var enclosing = _activeScope;
        var tracked = new HashSet<JSValueHandle>();
        _activeScope = tracked;

        var scope = new HandleScopeImpl(tracked, enclosing);
        try
        {
            return fn(scope);
        }
        finally
        {
            _activeScope = enclosing;
            foreach (var handle in tracked)
                handle.Dispose();
        }
    }

    /// <summary>
    /// Create a QuickJS function backed by a host callback whose registration is
    /// tied to the returned handle: disposing the handle unregisters the callback.
    ///
    /// <para>
    /// Use this for short-lived callbacks — e.g. a visitor passed to
    /// <c>Map.prototype.forEach</c> — where the name is an implementation detail.
    /// <see cref="NewHostFunction"/> keeps its callback registered for the lifetime
    /// of the VM (by design, so that names can be re-registered after a snapshot is
    /// restored), which makes it unsuitable for callbacks created in a loop.
    /// </para>
    ///
    /// <para>
    /// The guest must not retain the function past disposal: calling it after
    /// the handle is disposed throws, because the callback is gone. Ephemeral
    /// functions do not survive snapshot/restore.
    /// </para>
    /// </summary>
    public JSValueHandle NewEphemeralFunction(HostFunction fn)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(QuickJs));
        ArgumentNullException.ThrowIfNull(fn);

        var name = $"__ephemeral:{_nextInternalId++}";
        var handle = NewInternalFunction(name, fn);
        handle._onDispose = () =>
        {
            if (!_disposed) _hostCallbacks.Remove(name);
        };
        return handle;
    }

    /// <summary>
    /// Create a short-lived QuickJS function backed by an async host callback.
    /// The callback returns immediately with a QuickJS promise, which settles when
    /// the returned task completes.
    /// </summary>
    public JSValueHandle NewEphemeralFunction(AsyncHostAction fn)
        => NewEphemeralFunction(WrapAsyncHostAction(fn));

    /// <summary>
    /// Create a short-lived QuickJS function backed by an async host callback.
    /// The callback returns immediately with a QuickJS promise, which settles when
    /// the returned task completes.
    /// </summary>
    public JSValueHandle NewEphemeralFunction(AsyncHostFunction fn)
        => NewEphemeralFunction(WrapAsyncHostFunction(fn));

    /// <summary>
    /// Remove a host callback registered with <see cref="NewHostFunction"/> or
    /// <see cref="RegisterHostCallback"/>. Returns <c>true</c> if a callback was
    /// removed.
    ///
    /// Any QuickJS function still referencing the name will throw when called,
    /// so only unregister once the guest can no longer reach it.
    /// </summary>
    public bool UnregisterHostCallback(string name)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _hostCallbacks.Remove(name);
    }

    public object? Dump(JSValueHandle handle)
    {
        ThrowIfDisposed();
        return ValueMarshalling.Dump(this, handle);
    }

    public JSValueHandle HostToHandle(Task task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return HostTaskToHandle(task);
    }

    public JSValueHandle HostToHandle<T>(Task<T> task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return HostTaskToHandle(task);
    }

    public JSValueHandle HostToHandle(object? value)
    {
        ThrowIfDisposed();
        return ValueMarshalling.HostToHandle(this, value);
    }

    public Snapshot Snapshot()
        => new(LiveExports.Memory.GetSpan<byte>(0).ToArray(), Exports.StackPointerValue, Exports.GetRuntimePtr(), Exports.GetContextPtr(), Array.Empty<SnapshotExtension>());

    public void RunGc() => LiveExports.RunGc();

    public int GcThreshold
    {
        get => LiveExports.GetGcThreshold();
        set => LiveExports.SetGcThreshold(value);
    }

    /// <summary>
    /// Get detailed memory usage statistics from the QuickJS runtime.
    /// Returns counts and sizes for atoms, strings, objects, functions, etc.
    /// </summary>
    public MemoryUsage GetMemoryUsage()
    {
        ThrowIfDisposed();
        const int fieldCount = 27;
        var bufPtr = Exports.WasmMalloc(fieldCount * 8);
        try
        {
            Exports.ComputeMemoryUsage(bufPtr);
            var bytes = WasmMemoryAccessor.ReadBytes(Exports.Memory, bufPtr, fieldCount * 8);
            long ReadI64(int idx) => System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(idx * 8, 8));
            return new MemoryUsage
            {
                MallocSize = ReadI64(0),
                MallocLimit = ReadI64(1),
                MemoryUsedSize = ReadI64(2),
                MallocCount = ReadI64(3),
                MemoryUsedCount = ReadI64(4),
                AtomCount = ReadI64(5),
                AtomSize = ReadI64(6),
                StrCount = ReadI64(7),
                StrSize = ReadI64(8),
                ObjCount = ReadI64(9),
                ObjSize = ReadI64(10),
                PropCount = ReadI64(11),
                PropSize = ReadI64(12),
                ShapeCount = ReadI64(13),
                ShapeSize = ReadI64(14),
                JsFuncCount = ReadI64(15),
                JsFuncSize = ReadI64(16),
                JsFuncCodeSize = ReadI64(17),
                JsFuncPc2LineCount = ReadI64(18),
                JsFuncPc2LineSize = ReadI64(19),
                CFuncCount = ReadI64(20),
                ArrayCount = ReadI64(21),
                FastArrayCount = ReadI64(22),
                FastArrayElements = ReadI64(23),
                BinaryObjectCount = ReadI64(24),
                BinaryObjectSize = ReadI64(25),
                AllocatedSize = ReadI64(26),
            };
        }
        finally
        {
            Exports.WasmFree(bufPtr);
        }
    }

    /// <summary>
    /// Bytes currently allocated from WASM linear memory by the QuickJS runtime: the value
    /// <see cref="QuickJsOptions.MemoryLimit"/> is enforced against.
    ///
    /// <para>
    /// Constant-time: it reads a counter updated on every allocation and free, so it suits
    /// frequent sampling (for example, on every host call). <see cref="GetMemoryUsage"/> walks
    /// the whole heap, so its cost grows with heap size.
    /// </para>
    /// <para>
    /// This is not <see cref="MemoryUsage.MallocSize"/>, which counts the bytes QuickJS hands
    /// out: this value also counts allocator rounding and partially filled small-object arenas,
    /// so the two differ slightly (typically by a few percent on a large heap).
    /// </para>
    /// </summary>
    public long GetAllocatedSize() => LiveExports.GetAllocatedSize();

    public string TypeOf(JSValueHandle handle)
    {
        ThrowIfDisposed();
        if (handle.IsUndefined) return "undefined";
        if (handle.IsNull) return "object";
        if (handle.IsBool) return "boolean";
        if (handle.IsNumber) return "number";
        if (handle.IsBigInt) return "bigint";
        if (handle.IsString) return "string";
        if (handle.IsSymbol) return "symbol";
        if (handle.IsFunction) return "function";
        if (handle.IsObject) return "object";
        return "unknown";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _activeScope = null;

        // Host tasks observing guest promises can no longer complete: fault them instead of
        // leaving their awaiters hanging.
        if (_promiseObservers.Count > 0)
        {
            var observers = _promiseObservers.ToArray();
            _promiseObservers.Clear();
            var disposed = new ObjectDisposedException(nameof(QuickJs));
            foreach (var cancel in observers)
            {
                cancel(disposed);
            }
        }

        // NB: Do NOT call Exports.Destroy() here. The C-side qjs_destroy calls
        // JS_FreeContext which leaves the runtime with a non-empty gc_obj_list.
        // When the Store is disposed the WASM instance tears down, triggering
        // JS_FreeRuntime which asserts on the non-empty list and calls abort().
        // Skipping the explicit JS_FreeContext avoids the assertion entirely —
        // the WASM linear memory is reclaimed by Wasmtime regardless.

        try
        {
            Store.Dispose();
        }
        catch
        {
        }

        _linker.Dispose();
    }

    private int DrainCompletedTaskBridges(bool scanAll)
    {
        // The queue only holds completed bridges, so draining it costs O(completed).
        // A task can report IsCompleted before its completion callback has enqueued it
        // (e.g. a TaskCompletionSource with RunContinuationsAsynchronously), so callers
        // that must see every completed task pass scanAll, which costs O(in flight).
        var count = 0;
        while (_completedTaskBridges.TryDequeue(out var bridgeId))
        {
            count += TryCompleteTaskBridge(bridgeId);
        }

        if (scanAll)
        {
            foreach (var entry in _pendingTaskBridges)
            {
                if (entry.Value.Task.IsCompleted)
                {
                    count += TryCompleteTaskBridge(entry.Key);
                }
            }
        }

        return count;
    }

    private int TryCompleteTaskBridge(int bridgeId)
    {
        if (!_pendingTaskBridges.TryRemove(bridgeId, out var pending))
        {
            return 0;
        }

        CompleteDeferredFromTask(pending.Task, pending.Deferred);
        return 1;
    }

    private static TaskCompletionSource NewTaskBridgeSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void OnTaskBridgeCompleted(int bridgeId)
    {
        _completedTaskBridges.Enqueue(bridgeId);
        Volatile.Read(ref _taskBridgeCompleted).TrySetResult();
    }

    private HostFunction WrapAsyncHostAction(AsyncHostAction callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return (thisValue, arguments) =>
        {
            try
            {
                return HostTaskToHandle(callback(thisValue, arguments));
            }
            catch (Exception ex)
            {
                return HostTaskToHandle(Task.FromException(ex));
            }
        };
    }

    private HostFunction WrapAsyncHostFunction(AsyncHostFunction callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return (thisValue, arguments) =>
        {
            try
            {
                return HostTaskToHandle(callback(thisValue, arguments));
            }
            catch (Exception ex)
            {
                return HostTaskToHandle(Task.FromException<object?>(ex));
            }
        };
    }

    private JSValueHandle HostTaskToHandle(Task task)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(QuickJs));

        var deferred = NewPromise();
        if (task.IsCompleted)
        {
            CompleteDeferredFromTask(task, deferred);
            return deferred.Handle;
        }

        var bridgeId = Interlocked.Increment(ref _nextPendingTaskBridgeId);
        _pendingTaskBridges[bridgeId] = new PendingTaskBridge(task, deferred);
        task.ContinueWith(
            static (_, state) =>
            {
                var (vm, id) = ((QuickJs, int))state!;
                vm.OnTaskBridgeCompleted(id);
            },
            (this, bridgeId),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return deferred.Handle;
    }

    /// <summary>
    /// Settle a bridged promise from its completed task. A result that cannot be converted
    /// (for example, one that exhausts the memory limit) rejects the guest promise with that
    /// failure rather than leaving it pending. A failure of the resolver itself propagates to
    /// the caller of <see cref="ExecutePendingJobs"/>.
    /// </summary>
    private void CompleteDeferredFromTask(Task task, Deferred deferred)
    {
        if (_disposed)
        {
            return;
        }

        JSValueHandle outcome;
        bool reject;
        try
        {
            (outcome, reject) = ConvertTaskOutcome(task);
        }
        catch (Exception ex)
        {
            if (_disposed)
            {
                return;
            }

            (outcome, reject) = (ExceptionToHandle(ex), true);
        }

        using (outcome)
        {
            if (reject)
            {
                deferred.Reject(outcome);
            }
            else
            {
                deferred.Resolve(outcome);
            }
        }
    }

    private (JSValueHandle Value, bool Reject) ConvertTaskOutcome(Task task)
    {
        if (task.IsCanceled)
        {
            return (NewError(new TaskCanceledException(task)), true);
        }

        if (task.IsFaulted)
        {
            // A JSException of this VM rejects with its original guest value.
            return (ExceptionToHandle(task.Exception?.InnerException ?? task.Exception!), true);
        }

        return TryGetTaskResult(task, out var result) ? (HostToHandle(result), false) : (UndefinedValue, false);
    }

    private static bool TryGetTaskResult(Task task, out object? result)
    {
        // Fast path: AsyncHostFunction callbacks return Task<object?>.
        if (task is Task<object?> objectTask)
        {
            result = objectTask.Result;
            return true;
        }

        var property = TaskResultProperties.GetOrAdd(task.GetType(), static type =>
        {
            var p = type.GetProperty("Result");
            return p is null || p.PropertyType.FullName == "System.Threading.Tasks.VoidTaskResult" ? null : p;
        });
        if (property is null)
        {
            result = null;
            return false;
        }

        result = property.GetValue(task);
        return true;
    }

    private sealed class HandleScopeImpl : IHandleScope
    {
        private readonly HashSet<JSValueHandle> _tracked;
        private readonly HashSet<JSValueHandle>? _enclosing;

        public HandleScopeImpl(HashSet<JSValueHandle> tracked, HashSet<JSValueHandle>? enclosing)
        {
            _tracked = tracked;
            _enclosing = enclosing;
        }

        public JSValueHandle Escape(JSValueHandle handle)
        {
            _tracked.Remove(handle);
            _enclosing?.Add(handle);
            return handle;
        }
    }
}
