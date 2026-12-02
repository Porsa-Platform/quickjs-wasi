# QuickJsWasi — .NET host

[![NuGet](https://img.shields.io/nuget/v/QuickJsWasi.svg)](https://www.nuget.org/packages/QuickJsWasi)

A .NET 10 library that embeds the [QuickJS-NG](https://github.com/nicowillis/quickjs-ng) JavaScript engine
compiled to a WASI reactor WebAssembly binary and exposes it through a clean C# API. The key features are:

> 📌 **A complete, runnable example covering every API feature is available in [`Sample.cs`](Sample.cs).**

- **Snapshotable** — freeze the full VM state (including pending Promises) to bytes and restore it instantly in a fresh instance.
- **ES Module loading** — supply a synchronous `ModuleLoader` to handle `import` statements.
- **Host functions** — expose .NET methods as first-class JavaScript functions.
- **Promise bridging** — drive the JS microtask queue and `await` QuickJS promises from .NET `Task`.
- **Sandboxed** — memory limits, stack limits, interrupt handlers, and selective intrinsic removal.
- **Zero native deps** — the entire QuickJS engine ships as an embedded WASM binary inside the NuGet package.
- **Cheap to create** — the WASM module is compiled once per process (per distinct binary) and shared by every VM, so a `CreateAsync`/`RestoreAsync` costs under a millisecond and VMs are created in parallel. Before 1.5.0 each one compiled the module afresh (~150 ms, serialized).

> **New in 1.6.0** (upstream quickjs-wasi 3.6.4–3.7.1, QuickJS-NG v0.18.0):
> - Exact BigInts of any size with `System.Numerics.BigInteger`: `NewBigInt`, `ToBigInteger` ([§6](#6-value-types)).
> - `GetAllocatedSize()`, a constant-time memory reading, and `MemoryUsage.AllocatedSize` ([§13](#13-memory-and-performance)).
> - Out-of-memory errors can no longer be caught by guest code; they always reach the host ([§13.1](#131-memory-limit)).
> - Creating values, host functions and promises throws `JSException` on failure instead of returning a broken handle ([§11](#11-error-handling)).
> - Promise fixes: `Dispose` faults pending `ResolvePromise`/`Settled` tasks; resolvers outlive `WithScope`; resolver failures throw ([§10](#10-promises-and-async)).

---

## Table of contents

1. [Installation](#1-installation)
2. [WASM provisioning](#2-wasm-provisioning)
3. [Creating a VM](#3-creating-a-vm)
4. [Evaluating JavaScript](#4-evaluating-javascript)
   - [Script mode](#41-script-mode)
   - [Module mode](#42-module-mode)
   - [Bytecode — compile + run](#43-bytecode--compile--run)
5. [ES Module loading](#5-es-module-loading)
6. [Value types](#6-value-types)
   - [Creating values](#61-creating-values)
   - [Reading values](#62-reading-values)
   - [Type checking](#63-type-checking)
7. [Property operations](#7-property-operations)
   - [Get / Set](#71-get--set)
   - [Define (with descriptor flags)](#72-define-with-descriptor-flags)
   - [Enumerate properties](#73-enumerate-properties)
   - [Property descriptors](#74-property-descriptors)
8. [Host functions](#8-host-functions)
9. [Calling JS functions from .NET](#9-calling-js-functions-from-net)
10. [Promises and async](#10-promises-and-async)
    - [Deferred — create a promise](#101-deferred--create-a-promise)
    - [ResolvePromise — await settlement](#102-resolvepromise--await-settlement)
    - [Executing the microtask queue](#103-executing-the-microtask-queue)
11. [Error handling](#11-error-handling)
12. [Value marshalling](#12-value-marshalling)
    - [Dump — JS → .NET](#121-dump--js--net)
    - [HostToHandle — .NET → JS](#122-hosttohandle--net--js)
13. [Memory and performance](#13-memory-and-performance)
    - [Memory limit](#131-memory-limit)
    - [Stack size](#132-stack-size)
    - [Garbage collection](#133-garbage-collection)
    - [Memory usage statistics](#134-memory-usage-statistics)
14. [Execution control](#14-execution-control)
    - [Interrupt handler](#141-interrupt-handler)
    - [Intrinsics — selectively disable builtins](#142-intrinsics--selectively-disable-builtins)
15. [Timezone configuration](#15-timezone-configuration)
16. [Snapshots](#16-snapshots)
    - [Capture and restore](#161-capture-and-restore)
    - [Binary serialisation](#162-binary-serialisation)
    - [Re-registering host callbacks](#163-re-registering-host-callbacks)
17. [Version information](#17-version-information)
18. [WasiShim — customising I/O](#18-wasishim--customising-io)
19. [Full API reference](#19-full-api-reference)
20. [Publish pipeline](#20-publish-pipeline)
21. [Build and test locally](#21-build-and-test-locally)
22. [Portable handles](#22-portable-handles)
23. [Lossless string transport](#23-lossless-string-transport)
24. [Benchmarks](#24-benchmarks)

---

## 1. Installation

```xml
<PackageReference Include="QuickJsWasi" Version="*" />
```

or

```sh
dotnet add package QuickJsWasi
```

The `quickjs.wasm` binary is embedded inside the NuGet package — no extra files needed.

---

## 2. WASM provisioning

When you install the NuGet package the WASM binary is embedded as a managed resource; `QuickJs.CreateAsync()` finds it automatically and no extra configuration is required.

If you want to supply your own WASM build (e.g. a custom instrumented build or a newer binary from the repo), set `WasmBytes`:

```csharp
var wasmBytes = await File.ReadAllBytesAsync("quickjs.wasm");
using var vm = await QuickJs.CreateAsync(new QuickJsOptions { WasmBytes = wasmBytes });
```

The module is compiled once per distinct binary and shared by every VM of the process (see [Creating VMs](#creating-vms--one-at-a-time-and-side-by-side)):

- **Identity is the content.** A binary is identified by the SHA-256 of its bytes, so two arrays with the same content share one compiled module. The first VM of a binary pays the compile (~150 ms); later ones cost under a millisecond.
- **Keep and reuse the array.** Each `byte[]` is also remembered by reference, so passing the same array again skips the hash (~0.4 ms for the 750 KB binary). Reading the file anew for every VM still works, just with that hash each time.
- **Don't mutate the array** after passing it: a reused array is matched by reference, so the module compiled from its first content would keep being used.
- **Compiled modules are kept for the life of the process.** Each distinct binary stays compiled (a few MB of machine code), so a host cycling through many different binaries grows memory. Your own binary and the embedded one are cached separately, even if their bytes are identical.

There is no option to pass an already-compiled Wasmtime `Module`, unlike TS's `WebAssembly.Module`: a Wasmtime module belongs to the `Engine` that compiled it, and the shared engine is internal. The cache gives the same benefit.

### Building from source

```sh
# Clone with submodules (quickjs-ng)
git clone --recurse-submodules https://github.com/Porsa-Platform/quickjs-wasi.git
cd quickjs-wasi

# Install wasi-sdk (the WASM C toolchain)
make setup

# Build just the core WASM reactor
make quickjs.wasm

# Copy into the library's Resources folder so it is embedded at build time
cp quickjs.wasm src/dotnet/QuickJsWasi/Resources/quickjs.wasm
```

---

## 3. Creating a VM

```csharp
using QuickJsWasi;

// Minimal — uses the embedded WASM binary
using var vm = await QuickJs.CreateAsync();

// With options
using var vm = await QuickJs.CreateAsync(new QuickJsOptions
{
    MemoryLimit   = 32 * 1024 * 1024,  // 32 MB JS heap
    MaxStackSize  = 256 * 1024,        // 256 KB JS stack (max QuickJs.MAX_STACK_SIZE)
    TimezoneOffset = TimezoneOffsetOption.Host,
});
```

`QuickJs` implements `IDisposable`. Always dispose the VM (or use `using`) to release the WASM instance.

---

## 4. Evaluating JavaScript

### 4.1 Script mode

```csharp
// Returns a JSValueHandle — must be disposed
using var result = vm.Eval("1 + 2");
Console.WriteLine(result.ToNumber()); // 3

// Second argument is the filename shown in stack traces
using var r2 = vm.Eval("throw new Error('oops')", filename: "myfile.js");
```

`Eval` throws `JSException` if the JavaScript throws.

### 4.2 Module mode

Module evaluation is async inside QuickJS. The returned handle is a Promise.

```csharp
// EvalFlags.TYPE_MODULE tells QuickJS to parse as an ES module
using var promise = vm.Eval(
    "const x = 42; export default x;",
    filename: "entry.mjs",
    flags: EvalFlags.TYPE_MODULE);

// Drive the microtask queue so the module body runs
vm.ExecutePendingJobs();

// Await the settlement
var result = await vm.ResolvePromise(promise);
if (result is JSPromiseResult.Fulfilled f)
{
    Console.WriteLine(vm.Dump(f.Value)); // module namespace object
    f.Value.Dispose();
}
```

`EvalFlags.ASYNC` works similarly for top-level `await` in script mode.

### 4.3 Bytecode — compile + run

Compile once, run many times (e.g., across multiple snapshot-restored VMs):

```csharp
// Compile — does not execute
byte[] bytecode = vm.Compile(
    "function greet(name) { return 'Hello, ' + name + '!'; }",
    filename: "greet.js",
    evalFlags: EvalFlags.TYPE_GLOBAL,
    compileFlags: CompileFlags.STRIP_DEBUG  // smaller output
);

// Execute the bytecode (defines the function in global scope)
using var evalResult = vm.EvalBytecode(bytecode);

// Call the function
using var greetFn = vm.Global.GetProp("greet");
using var arg     = vm.NewString("World");
using var retVal  = vm.CallFunction(greetFn, vm.Global, arg);
Console.WriteLine(retVal.ToManagedString()); // Hello, World!
```

---

## 5. ES Module loading

Provide a `ModuleLoader` to enable `import` statements inside the VM:

```csharp
// Pre-load module sources into a dictionary (loading must be synchronous)
var modules = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["math.js"]  = "export const add = (a, b) => a + b;",
    ["utils.js"] = "export function square(n) { return n * n; }",
};

using var vm = await QuickJs.CreateAsync(new QuickJsOptions
{
    ModuleLoader = new ModuleLoaderOptions
    {
        // (optional) Resolve import specifiers.
        // Called with (importingModule, rawSpecifier) — return the canonical name.
        Normalize = (baseName, specifier) =>
        {
            // Simple passthrough; real apps may resolve relative paths here
            return specifier;
        },

        // Load the source for a resolved module name.
        Load = name =>
        {
            if (modules.TryGetValue(name, out var src)) return src;
            throw new FileNotFoundException($"Module not found: {name}");
        },
    },
});

using var promise = vm.Eval(
    "import { add } from 'math.js'; export const result = add(3, 4);",
    filename: "<entry>",
    flags: EvalFlags.TYPE_MODULE);

vm.ExecutePendingJobs();

var settled = await vm.ResolvePromise(promise);
if (settled is JSPromiseResult.Fulfilled f)
{
    using (f.Value) // module namespace
    {
        using var r = f.Value.GetProp("result");
        Console.WriteLine(r.ToNumber()); // 7
    }
}
```

> **Important:** Both `Normalize` and `Load` are called synchronously from inside the WASM execution stack. They must return immediately — returning a `Task` or throwing from an `async` method will not work. Pre-fetch all module sources before calling `Eval`.

---

## 6. Value types

### 6.1 Creating values

```csharp
using System.Numerics; // BigInteger

// Primitives
using var str  = vm.NewString("hello");
using var num  = vm.NewNumber(3.14);
using var big  = vm.NewBigInt64(9_999_999_999L);
using var huge = vm.NewBigInt(BigInteger.Pow(2, 100)); // System.Numerics.BigInteger, any size, exact
using var sym  = vm.NewSymbol("mySymbol", isGlobal: false);
using var gsym = vm.NewSymbol("shared",   isGlobal: true); // Symbol.for("shared")

// Collections
using var obj  = vm.NewObject();
using var arr  = vm.NewArray();

// Binary data
byte[] raw  = new byte[] { 1, 2, 3 };
using var ab = vm.NewArrayBuffer(raw);    // JS ArrayBuffer
using var u8 = vm.NewUInt8Array(raw);     // JS Uint8Array

// Errors
using var err = vm.NewError("something went wrong");
using var err2 = vm.NewError(new InvalidOperationException("bad state"));

// Cached singletons (do NOT dispose these)
JSValueHandle undef = vm.UndefinedValue;
JSValueHandle nul   = vm.NullValue;
JSValueHandle t     = vm.TrueValue;
JSValueHandle f     = vm.FalseValue;
JSValueHandle glob  = vm.Global;
```

### 6.2 Reading values

```csharp
using var result = vm.Eval("({ x: 1, y: 'hi', z: true })");

using var x = result.GetProp("x");
Console.WriteLine(x.ToNumber());          // 1.0

using var y = result.GetProp("y");
Console.WriteLine(y.ToManagedString());   // hi

using var z = result.GetProp("z");
Console.WriteLine(vm.Exports.GetBool(z.Ptr) != 0); // True

// BigInt
using var bigVal = vm.Eval("9007199254740993n");
Console.WriteLine(bigVal.ToInt64());      // 9007199254740993

// BigInt of any size (ToInt64 wraps outside the 64-bit range)
using var wide = vm.Eval("2n ** 100n");
BigInteger exact = wide.ToBigInteger();   // 1267650600228229401496703205376

// ArrayBuffer / Uint8Array
using var buf = vm.Eval("new Uint8Array([10, 20, 30]).buffer");
byte[] bytes  = buf.ToByteArray();        // [10, 20, 30]

// Get the typeof as a string
Console.WriteLine(vm.TypeOf(x));          // "number"
```

### 6.3 Type checking

Every `JSValueHandle` exposes Boolean properties for fast, trap-free type testing:

```csharp
handle.IsUndefined   // typeof === 'undefined'
handle.IsNull        // value === null
handle.IsBool        // typeof === 'boolean'
handle.IsNumber      // typeof === 'number'
handle.IsString      // typeof === 'string'
handle.IsSymbol      // typeof === 'symbol'
handle.IsBigInt      // typeof === 'bigint'
handle.IsObject      // typeof === 'object' && value !== null
handle.IsArray       // Array.isArray()
handle.IsFunction    // typeof === 'function'
handle.IsError       // value instanceof Error
handle.IsPromise     // value instanceof Promise
handle.IsArrayBuffer // value instanceof ArrayBuffer
handle.IsProxy       // engine-level Proxy brand check (trap-free)
handle.IsMap         // engine-level Map brand check
handle.IsSet         // engine-level Set brand check
handle.IsDate        // engine-level Date brand check
handle.IsRegExp      // engine-level RegExp brand check
handle.IsWeakRef     // engine-level WeakRef brand check
handle.IsWeakMap     // engine-level WeakMap brand check
handle.IsWeakSet     // engine-level WeakSet brand check
handle.IsDataView    // engine-level DataView brand check
handle.IsException   // value is an internal JS exception sentinel
handle.ClassId       // raw QuickJS class ID (advanced use)
handle.ClassName     // engine class name, e.g. "Map" (trap-free, cannot be spoofed); null for primitives
handle.ConstructorName // constructor.name (reads properties: may run getters / proxy traps)
handle.TypeOf        // same as vm.TypeOf(handle)
handle.PromiseState  // 0 = pending, 1 = fulfilled, 2 = rejected
```

`Consume` uses a handle and disposes it in one step:

```csharp
double n = vm.Eval("6 * 7").Consume(h => h.ToNumber()); // 42, handle disposed
```

Example — safe value extraction:

```csharp
using var val = vm.Eval("Math.random()");
if (val.IsNumber)
{
    double n = val.ToNumber();
    Console.WriteLine($"Got a number: {n}");
}
```

---

## 7. Property operations

### 7.1 Get / Set

```csharp
using var obj = vm.NewObject();
using var num = vm.NewNumber(42);
obj.SetProp("answer", num);

using var got = obj.GetProp("answer");
Console.WriteLine(got.ToNumber()); // 42

// Symbol key
using var sym = vm.NewSymbol("tag", isGlobal: false);
using var tag = vm.NewString("MyObject");
obj.SetProp(sym, tag);

using var tagGot = obj.GetProp(sym);
Console.WriteLine(tagGot.ToManagedString()); // MyObject
```

### 7.2 Define (with descriptor flags)

`DefineProp` mirrors `Object.defineProperty()` — all flags default to `false`:

```csharp
using var obj = vm.NewObject();
using var val = vm.NewString("constant");

// Read-only, non-configurable, enumerable
obj.DefineProp("PI", val, configurable: false, writable: false, enumerable: true);

// Verify it cannot be reassigned
vm.Global.SetProp("obj", obj);
vm.Eval("try { obj.PI = 'changed'; } catch(e) {}");
using var check = obj.GetProp("PI");
Console.WriteLine(check.ToManagedString()); // constant
```

### 7.3 Enumerate properties

```csharp
using var obj = vm.Eval("({ a: 1, b: 2, c: 3 })");

// Enumerable string keys only (Object.keys)
string[] keys = obj.Keys();                    // ["a", "b", "c"]

// All own string keys including non-enumerable (Object.getOwnPropertyNames)
string[] allKeys = obj.GetOwnPropertyNames();

// All own keys including symbols (Reflect.ownKeys)
IReadOnlyList<object> ownKeys = obj.GetOwnPropertyKeys();
foreach (var k in ownKeys)
{
    if (k is string s) Console.WriteLine($"string key: {s}");
    else if (k is JSValueHandle sh)
    {
        Console.WriteLine($"symbol key");
        sh.Dispose(); // caller owns symbol handles
    }
}

// Check for a specific own property
bool has = obj.HasOwnProperty("a"); // true
bool en  = obj.PropertyIsEnumerable("a"); // true

// Walk the prototype chain
using var proto = obj.GetPrototypeOf();
```

### 7.4 Property descriptors

`GetOwnPropertyDescriptor` retrieves the raw descriptor without invoking getters:

```csharp
using var obj = vm.Eval(@"
    const o = {};
    Object.defineProperty(o, 'x', { value: 99, writable: false, enumerable: true, configurable: false });
    Object.defineProperty(o, 'y', { get() { return 42; }, configurable: true });
    o
");

// Data property
using var dx = obj.GetOwnPropertyDescriptor("x");
if (dx is not null)
{
    using (dx)
    {
        Console.WriteLine(dx.Value!.ToNumber());   // 99
        Console.WriteLine(dx.Writable);             // false
        Console.WriteLine(dx.Enumerable);           // true
        Console.WriteLine(dx.Configurable);         // false
    }
}

// Accessor property
using var dy = obj.GetOwnPropertyDescriptor("y");
if (dy is not null)
{
    using (dy)
    {
        Console.WriteLine(dy.Get!.IsFunction); // true — the getter function
        Console.WriteLine(dy.Set!.IsUndefined); // true — no setter
    }
}

// Non-existent property
var noDesc = obj.GetOwnPropertyDescriptor("missing"); // null
```

---

## 8. Host functions

Expose .NET delegates as JS functions:

```csharp
// Register a host function (must have a unique name per VM instance)
using var addFn = vm.NewHostFunction("add", (thisVal, args) =>
{
    double a = args[0].ToNumber();
    double b = args[1].ToNumber();
    return vm.NewNumber(a + b);
}, argCount: 2);

vm.Global.SetProp("add", addFn);
using var result = vm.Eval("add(10, 32)");
Console.WriteLine(result.ToNumber()); // 42
```

Throw a JS exception from a host function by throwing a `JSException` or any other exception:

```csharp
using var fn = vm.NewHostFunction("mustBePositive", (_, args) =>
{
    if (args[0].ToNumber() < 0)
        throw new ArgumentException("Value must be positive");
    return args[0].Dup(); // return a duplicate of the argument
});
vm.Global.SetProp("mustBePositive", fn);

try
{
    vm.Eval("mustBePositive(-1)");
}
catch (JSException ex)
{
    Console.WriteLine(ex.Message); // Value must be positive
}
```

How a host exception reaches the guest:

- A `JSException` from the same VM rethrows its **original guest value** (so `e === original` holds in a
  guest `catch`). The guest gets its own reference, so your handle stays usable.
- A `JSException` whose handle was already disposed becomes a new `Error` with the same `name` and `message`.
- Any other exception becomes an `Error` whose `name` is the .NET type name.
- If building that `Error` runs out of memory, the out-of-memory error is thrown instead.

`NewHostFunction` throws `JSException` if the guest function cannot be created (e.g. out of memory). The
callback is then **not** registered, so the name stays free for a later attempt.

Async host callbacks are also supported. They return a QuickJS `Promise`
immediately and settle it when the returned `Task` completes:

```csharp
using var loadFn = vm.NewHostFunction("loadFile", async (_, args) =>
{
    byte[] bytes = await File.ReadAllBytesAsync(args[0].ToManagedString());
    return new { size = bytes.Length };
});
vm.Global.SetProp("loadFile", loadFn);
```

> **Important:** QuickJS's microtask queue still does not run automatically.
> Use `await vm.ExecutePendingJobsAsync()` to drive guest-side `await` / `.then()`
> chains that depend on async host callbacks: it runs the queue, awaits any host
> tasks still in flight, delivers their results, and repeats until nothing is left.
> `ExecutePendingJobs()` only delivers tasks that have *already* completed when it
> is called, so a task finishing a moment later (e.g. an `async` lambda whose
> continuation is still queued on the thread pool) would be missed.

```csharp
using var promise = vm.Eval("loadFile('data.bin').then(r => r.size)");
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
await vm.ExecutePendingJobsAsync(cts.Token); // bound the wait in case a host task never completes
```

### 8.1 Ephemeral functions

Use `NewEphemeralFunction` when you need an anonymous, one-shot host callback whose lifetime is tied to a C# scope rather than a persistent name. Disposing the returned handle automatically unregisters the callback — any subsequent JS call to that function throws `JSException`.

```csharp
// The callback is alive as long as the handle is alive.
using var fn = vm.NewEphemeralFunction((thisVal, args) =>
{
    Console.WriteLine("called with: " + args[0].ToManagedString());
    return vm.UndefinedValue;
});

vm.Global.SetProp("cb", fn);
vm.Eval("cb('hello')"); // prints "called with: hello"

// After the using block, fn is disposed → callback unregistered
// vm.Eval("cb('again')"); // ← would throw JSException
```

To unregister a named host function explicitly:

```csharp
vm.RegisterHostCallback("log", (_, args) => { /* ... */ return vm.UndefinedValue; });
vm.UnregisterHostCallback("log");
// any subsequent guest call to the JS function named "log" throws
```

> **Important:** Both disposed ephemeral handles and explicitly unregistered callbacks cause the
> corresponding JS function to **throw `JSException`** when called, not silently return `undefined`.
> This ensures orphaned calls fail loudly.

---

## 9. Calling JS functions from .NET

```csharp
// Call a function stored in a variable
vm.Eval("function square(n) { return n * n; }");
using var squareFn = vm.Global.GetProp("square");
using var arg      = vm.NewNumber(7);
using var result   = vm.CallFunction(squareFn, vm.Global, arg);
Console.WriteLine(result.ToNumber()); // 49

// Call a method on an object (this = the object)
using var obj  = vm.Eval("({ x: 10, double() { return this.x * 2; } })");
using var meth = obj.GetProp("double");
using var ret  = vm.CallFunction(meth, obj);  // this = obj
Console.WriteLine(ret.ToNumber()); // 20
```

---

## 10. Promises and async

### 10.1 Deferred — create a promise

`Deferred` lets .NET code control a JS promise from the outside:

```csharp
// Expose a host function that returns a promise resolved later by .NET
Deferred? pendingDeferred = null;

using var getPromise = vm.NewHostFunction("getPromise", (_, _) =>
{
    pendingDeferred = vm.NewPromise();
    return pendingDeferred.Handle; // caller owns a dup; Deferred.Handle is separate
});
vm.Global.SetProp("getPromise", getPromise);

vm.Eval("getPromise().then(v => console.log('Resolved:', v))");
vm.ExecutePendingJobs();

// ... later, resolve from .NET:
using var resolvedValue = vm.NewString("done!");
pendingDeferred!.Resolve(resolvedValue);
vm.ExecutePendingJobs(); // runs the .then callback → prints "Resolved: done!"
```

To reject instead of resolve use `pendingDeferred.Reject(errorHandle)`.

- **One-shot:** only the first `Resolve`/`Reject` settles the promise; later calls are no-ops.
- **Failures throw:** if the resolver itself throws, `Resolve`/`Reject` throw a `JSException`. The pair is
  released anyway and is not retried.
- **Scopes:** created inside `WithScope`, only `Handle` is disposed when the scope closes. The private
  resolvers survive, so you can still settle the promise afterwards.

`Deferred.Settled` is a `Task` that completes when the guest promise actually settles, which can be later
than the `Resolve` call (e.g. when resolving with another pending promise). It completes during
`ExecutePendingJobs`, faults with `ObjectDisposedException` if the VM is disposed first, and runs no guest
code to subscribe:

```csharp
var settled = deferred.Settled;   // subscribe (read while Handle is alive)
deferred.Resolve(value);
vm.ExecutePendingJobs();
await settled;
```

### 10.2 ResolvePromise — await settlement

`ResolvePromise` bridges a QuickJS promise to a .NET `Task<JSPromiseResult>`:

```csharp
// Module eval returns a promise
using var promise = vm.Eval(
    "new Promise(resolve => setTimeout(() => resolve(123), 0))",
    flags: EvalFlags.ASYNC);

// Start the task before pumping — it attaches .then/.catch internally
var task = vm.ResolvePromise(promise);

// Pump microtasks until the promise settles
vm.ExecutePendingJobs();

// task completes synchronously on the current thread once jobs are pumped
var settled = await task;

switch (settled)
{
    case JSPromiseResult.Fulfilled f:
        Console.WriteLine(f.Value.ToNumber()); // 123
        f.Value.Dispose();
        break;
    case JSPromiseResult.Rejected r:
        Console.WriteLine(r.Error.ToManagedString());
        r.Error.Dispose();
        break;
}
```

`HostToHandle` also accepts `Task` / `Task<T>` and bridges them to QuickJS
promises using the same mechanism:

```csharp
var tcs = new TaskCompletionSource<string>();
using var promise = vm.HostToHandle(tcs.Task);

var task = vm.ResolvePromise(promise);
tcs.SetResult("done");
vm.ExecutePendingJobs();

var settled = await task;
```

If the handle passed to `ResolvePromise` is not a promise, it is treated as an immediately fulfilled value.

- **You own the result handle**, even when `ResolvePromise` is called inside `WithScope`.
- **Disposal:** if the VM is disposed before the promise settles, the task faults with
  `ObjectDisposedException` instead of never completing.
- **Setup failure:** if subscribing to the promise fails, the returned task faults with that error.

When a bridged `Task` completes, its outcome is delivered during `ExecutePendingJobs[Async]`:

- **Conversion failure:** if the result cannot be converted to a guest value (e.g. it exhausts
  `MemoryLimit`), the guest promise is **rejected** with that error rather than left pending.
- **Delivery failure:** if delivering it fails anyway (the resolver throws), the exception is thrown from
  `ExecutePendingJobs` to you; the VM stays usable.

### 10.3 Executing the microtask queue

QuickJS's job queue does **not** run automatically. You must call `ExecutePendingJobs()` after any code that enqueues microtasks (Promise reactions, `queueMicrotask`, etc.):

```csharp
vm.Eval("Promise.resolve(42).then(v => console.log(v))");
int jobsRun = vm.ExecutePendingJobs(); // prints "42", returns 1
```

When async host callbacks are involved, use `await vm.ExecutePendingJobsAsync(cancellationToken)`
instead (see [section 8](#8-host-functions)): it also waits for in-flight host tasks and keeps
pumping until both the queue and the host tasks are drained.

If a job fails (for example, the interrupt handler stopped it, or it ran out of memory),
`ExecutePendingJobs` throws a `JSException` carrying the job's **original** error (e.g. message
`interrupted`). The remaining jobs stay queued and the VM stays usable: call it again to continue.
If host code disposes the VM while a result is being delivered, it throws `ObjectDisposedException`.

---

## 11. Error handling

JavaScript exceptions surface as `JSException` (which extends `Exception`):

```csharp
try
{
    vm.Eval("undefined.property"); // TypeError
}
catch (JSException ex)
{
    Console.WriteLine(ex.Name);     // TypeError
    Console.WriteLine(ex.Message);  // Cannot read properties of undefined
    Console.WriteLine(ex.JsStack);  // JS stack trace (may be null)

    // ex.Handle is a live JSValueHandle to the QuickJS error object
    using var handle = ex.Handle;
    using var code = handle.GetProp("code"); // custom properties
}
```

Create error values manually:

```csharp
// From a message string
using var err1 = vm.NewError("something failed");

// From a .NET exception (copies message, name, stack)
using var err2 = vm.NewError(new InvalidOperationException("bad state"));

// Get the pending exception without throwing
using var exc = vm.GetException();
```

Creating guest values can fail too, most often when `MemoryLimit` is reached. `NewString`, `NewObject`,
`NewArray`, `NewSymbol`, `NewArrayBuffer`, `NewUInt8Array`, `NewBigInt`/`NewBigInt64`, `NewError`,
`NewHostFunction`, `NewEphemeralFunction`, `NewPromise` and `HostToHandle` all throw a `JSException` on failure.
They never return an exception handle, and anything partially built (e.g. half of an array) is released:

```csharp
try
{
    using var big = vm.HostToHandle(hugeDictionary);
}
catch (JSException ex) when (ex.Name == "InternalError") // "out of memory"
{
    // nothing leaked; the VM is still usable
}
```

A `JSException` thrown inside `WithScope` survives the scope closing: its `Handle` is still alive when you
catch it outside, and you dispose it.

---

## 12. Value marshalling

### 12.1 Dump — JS → .NET

`Dump` converts a `JSValueHandle` into a native .NET value:

| JS type                     | .NET type                              |
| --------------------------- | -------------------------------------- |
| `undefined`                 | `QuickJs.Undefined` (singleton object) |
| `null`                      | `null`                                 |
| `boolean`                   | `bool`                                 |
| `number`                    | `double`                               |
| `string`                    | `string`                               |
| `bigint`                    | `long`, or `BigInteger` beyond 64 bits |
| `symbol` (global)           | `JsSymbol` record                      |
| `symbol` (local)            | `QuickJs.Undefined`                    |
| `ArrayBuffer` / typed array | `byte[]`                               |
| `Error`                     | `Exception`                            |
| `function`                  | `QuickJs.Undefined`                    |
| `Array`                     | `object?[]`                            |
| plain `object`              | `Dictionary<string, object?>`          |

```csharp
using var val = vm.Eval("({ name: 'Alice', scores: [95, 87, 100], active: true })");
var dumped = vm.Dump(val);
// dumped is Dictionary<string, object?> {
//   "name"   → "Alice",
//   "scores" → object?[] { 95.0, 87.0, 100.0 },
//   "active" → true
// }
```

Circular references in objects/arrays are handled gracefully — the already-visited object is returned instead of recursing infinitely.

### 12.2 HostToHandle — .NET → JS

`HostToHandle` converts common .NET values into `JSValueHandle`:

```csharp
using var h1 = vm.HostToHandle(null);              // JS null
using var h2 = vm.HostToHandle(QuickJs.Undefined); // JS undefined
using var h3 = vm.HostToHandle(42.0);              // JS number
using var h4 = vm.HostToHandle("hello");           // JS string
using var h5 = vm.HostToHandle(true);              // JS boolean
using var h6 = vm.HostToHandle(9999999999L);       // JS BigInt
using var h6b = vm.HostToHandle(BigInteger.Pow(2, 100)); // JS BigInt, exact
using var h7 = vm.HostToHandle(new byte[]{1,2,3}); // JS ArrayBuffer

// Arrays and dictionaries become JS arrays/objects
using var h8  = vm.HostToHandle(new[] { 1, 2, 3 });
using var h9  = vm.HostToHandle(new Dictionary<string, object?> { ["x"] = 1 });

// POCOs become plain JS objects (public readable properties)
using var h10 = vm.HostToHandle(new { Name = "Bob", Age = 30 });

// Tasks become JS promises
using var h11 = vm.HostToHandle(Task.FromResult<object?>(new { ok = true }));
```

---

## 13. Memory and performance

### 13.1 Memory limit

Cap the JS heap to prevent run-away allocations:

```csharp
using var vm = await QuickJs.CreateAsync(new QuickJsOptions
{
    MemoryLimit = 16 * 1024 * 1024, // 16 MB
});

try
{
    vm.Eval("new Array(10_000_000).fill(0)"); // may throw
}
catch (JSException ex) when (ex.Name == "InternalError")
{
    Console.WriteLine("OOM: " + ex.Message);
}
```

Out-of-memory errors are **uncatchable by guest code** (quickjs-ng 0.18): guest `catch`/`finally`
blocks are skipped and the error always reaches the host as a `JSException`, leaving the VM usable.
Host-side construction (`NewString`, `NewObject`, `NewError`, `HostToHandle`, `NewHostFunction`,
`NewPromise`, …) also throws a `JSException` when the guest runs out of memory, instead of
returning an exception handle; partially built values are released.

To sample memory cheaply, `vm.GetAllocatedSize()` returns the bytes the runtime has allocated, the
value `MemoryLimit` is enforced against. It is constant-time, unlike `GetMemoryUsage()`, which walks
the whole heap; `MemoryUsage.AllocatedSize` reports the same value.

### 13.2 Stack size

Limit the native call stack depth (useful in sandboxes). The shipped WASM binary has a
1 MiB linker-defined stack; the maximum safe value is 512 KiB (`512 * 1024`), which
leaves headroom for native frames and stack-overflow exception handling:

```csharp
using var vm = await QuickJs.CreateAsync(new QuickJsOptions
{
    MaxStackSize = 256 * 1024, // 256 KB
});
```

Set to `0` to disable the QuickJS stack guard entirely. Values outside `0`…`QuickJs.MAX_STACK_SIZE`
throw `ArgumentOutOfRangeException` from `CreateAsync` / `RestoreAsync`.

### 13.3 Garbage collection

QuickJS runs GC automatically via a configurable threshold. You can also trigger it manually:

```csharp
// Trigger GC now
vm.RunGc();

// Read or change the auto-GC threshold (in bytes allocated since last GC)
long threshold = vm.GcThreshold;
vm.GcThreshold = 4 * 1024 * 1024; // trigger GC every 4 MB

// Disable automatic GC (GC only runs when you call RunGc())
vm.GcThreshold = 0;
```

### 13.4 Memory usage statistics

Get a detailed breakdown of the JS runtime's memory use:

```csharp
MemoryUsage usage = vm.GetMemoryUsage();

Console.WriteLine($"Malloc size:        {usage.MallocSize:N0} bytes");
Console.WriteLine($"Malloc limit:       {usage.MallocLimit:N0} bytes");
Console.WriteLine($"Memory used:        {usage.MemoryUsedSize:N0} bytes");
Console.WriteLine($"Objects:            {usage.ObjCount}");
Console.WriteLine($"Strings:            {usage.StrCount}");
Console.WriteLine($"JS functions:       {usage.JsFuncCount}");
Console.WriteLine($"Atoms:              {usage.AtomCount}");
Console.WriteLine($"Array count:        {usage.ArrayCount}");
Console.WriteLine($"Binary objects:     {usage.BinaryObjectCount}");
Console.WriteLine($"Allocated:          {usage.AllocatedSize:N0} bytes"); // what MemoryLimit is enforced against
```

26 fields mirror the QuickJS `JSMemoryUsage` struct. `AllocatedSize` is the runtime's allocation counter,
the same value as `vm.GetAllocatedSize()`. Prefer `GetAllocatedSize()` for frequent sampling: it is
constant-time, while `GetMemoryUsage()` walks the whole heap.

---

## 14. Execution control

### 14.1 Interrupt handler

Use an interrupt handler to implement timeouts or step limits. The handler is called approximately once per bytecode instruction:

```csharp
var deadline = DateTimeOffset.UtcNow.AddSeconds(2);

using var vm = await QuickJs.CreateAsync(new QuickJsOptions
{
    InterruptHandler = () => DateTimeOffset.UtcNow > deadline,
});

try
{
    vm.Eval("while(true){}");
}
catch (JSException ex) when (ex.Name == "InternalError")
{
    Console.WriteLine("Interrupted: " + ex.Message);
}
```

### 14.2 Intrinsics — selectively disable builtins

By default all built-in JavaScript features are available. Pass a bitmask to `Intrinsics` to create a minimal, hardened sandbox:

```csharp
// Disable eval() and Function(). Note: in this build, Intrinsics.EVAL also
// controls the VM's source evaluation/compile path, so host-side vm.Eval(...)
// and vm.Compile(...) will not work when this intrinsic is removed.
int intrinsics = Intrinsics.ALL & ~Intrinsics.EVAL;

using var vm = await QuickJs.CreateAsync(new QuickJsOptions
{
    Intrinsics = intrinsics,
});

try
{
    vm.Eval("eval('1+1')"); // throws ReferenceError — eval is not defined
}
catch (JSException) { }
```

Available flags:

| Constant                   | Description                               |
| -------------------------- | ----------------------------------------- |
| `Intrinsics.DATE`          | `Date`                                    |
| `Intrinsics.EVAL`          | `eval()` / `Function()`                   |
| `Intrinsics.REGEXP`        | `RegExp`                                  |
| `Intrinsics.JSON`          | `JSON`                                    |
| `Intrinsics.PROXY`         | `Proxy` / `Reflect`                       |
| `Intrinsics.MAP_SET`       | `Map` / `Set` / `WeakMap` / `WeakSet`     |
| `Intrinsics.TYPED_ARRAYS`  | `ArrayBuffer` / typed arrays / `DataView` |
| `Intrinsics.PROMISE`       | `Promise` / `async`/`await`               |
| `Intrinsics.BIG_INT`       | `BigInt`                                  |
| `Intrinsics.WEAK_REF`      | `WeakRef` / `FinalizationRegistry`        |
| `Intrinsics.PERFORMANCE`   | `performance.now()`                       |
| `Intrinsics.DOM_EXCEPTION` | `DOMException`                            |
| `Intrinsics.ATOB_BTOA`     | `atob()` / `btoa()`                       |
| `Intrinsics.ALL`           | All intrinsics (default)                  |

---

## 15. Timezone configuration

Control the timezone offset used by `Date` inside the sandbox:

```csharp
// Mirror the host machine's local timezone, DST included (default).
// Before 1.4.0 this was always UTC regardless of the host timezone.
TimezoneOffset = TimezoneOffsetOption.Host

// Fixed UTC offset (minutes west of UTC, same sign convention as Date.getTimezoneOffset())
TimezoneOffset = TimezoneOffsetOption.Fixed(-60)  // UTC+1

// Dynamic callback — return minutes west of UTC for a given epoch-second
TimezoneOffset = TimezoneOffsetOption.Callback(epochSecs =>
{
    // DST-aware custom logic, e.g. via NodaTime
    return (int)TimeZoneInfo.Local.GetUtcOffset(
        DateTimeOffset.FromUnixTimeSeconds(epochSecs)).TotalMinutes * -1;
})
```

---

## 16. Snapshots

A snapshot captures the **entire VM state** — heap, stack, pending promises, all global variables — as a plain byte array. You can restore it in a new VM instance instantly.

### 16.1 Capture and restore

```csharp
// Create and populate a VM
using var vm1 = await QuickJs.CreateAsync(new QuickJsOptions { WasmBytes = wasmBytes });
vm1.Eval("var counter = 0; function inc() { return ++counter; }");
vm1.Eval("inc(); inc();"); // counter is now 2

// Capture
Snapshot snap = vm1.Snapshot();

// Restore into a fresh VM
using var vm2 = await QuickJs.RestoreAsync(snap, new QuickJsOptions { WasmBytes = wasmBytes });

// State is preserved
using var r = vm2.Eval("inc()"); // counter continues at 3
Console.WriteLine(r.ToNumber()); // 3
```

### 16.2 Binary serialisation

Serialise a snapshot to bytes (for storage or transport) and deserialise it back:

```csharp
Snapshot snap   = vm.Snapshot();
byte[]   bytes  = Snapshot.Serialize(snap);

// Persist
await File.WriteAllBytesAsync("vm.snapshot", bytes);

// Load later
byte[]   loaded  = await File.ReadAllBytesAsync("vm.snapshot");
Snapshot restored = Snapshot.Deserialize(loaded);
using var vm2 = await QuickJs.RestoreAsync(restored, options);
```

The binary format is identical to the TypeScript `serializeSnapshot` / `deserializeSnapshot` format, so snapshots are portable between the two runtimes (for snapshots without native extensions).

### 16.3 Re-registering host callbacks

Host functions (registered with `NewHostFunction`) are stored by name inside the snapshot, but the .NET delegates are **not**. After `RestoreAsync` you must re-bind the delegates using `RegisterHostCallback` — this does not create a new WASM function object:

> **Important:** If you call a guest function whose host callback has not been re-registered
> after restore (or was removed with `UnregisterHostCallback`, or was from an ephemeral
> handle that was disposed), the call **throws a `JSException`** rather than silently
> returning `undefined`. This ensures snapshot-restore bugs fail loudly.

```csharp
// Before snapshot
using var fn = vm1.NewHostFunction("log", (_, args) =>
{
    Console.WriteLine(args[0].ToManagedString());
    return vm1.UndefinedValue;
});
vm1.Global.SetProp("log", fn);
var snap = vm1.Snapshot();

// After restore
using var vm2 = await QuickJs.RestoreAsync(Snapshot.Deserialize(Snapshot.Serialize(snap)), options);

// Re-register the delegate — the JS function object already exists in the restored heap
vm2.RegisterHostCallback("log", (_, args) =>
{
    Console.WriteLine("Restored: " + args[0].ToManagedString());
    return vm2.UndefinedValue;
});

vm2.Eval("log('hello from restored VM')"); // prints "Restored: hello from restored VM"
```

---

## 17. Version information

```csharp
IReadOnlyDictionary<string, string> versions = vm.Versions; // cached
Console.WriteLine(versions["quickjs-wasi"]); // QuickJsWasi package version, e.g. "1.4.0"
Console.WriteLine(versions["quickjs"]);      // QuickJS-NG engine version, e.g. "0.17.0"
```

---

## 18. WasiShim — customising I/O

By default `console.log` inside QuickJS writes to `stdout` and `console.error` to `stderr`. To intercept or redirect this output, subclass `WasiShim` and override `FdWrite`:

```csharp
public sealed class CapturingWasiShim : WasiShim
{
    private readonly List<string> _output = new();
    public IReadOnlyList<string> Output => _output;

    public override int FdWrite(
        Wasmtime.Memory memory, Wasmtime.Caller caller,
        int fd, int iovsPtr, int iovsLen, int nwrittenPtr)
    {
        // Capture stdout only; delegate stderr to base
        if (fd == 1)
        {
            // Read the iovec structs and accumulate text
            var span = memory.GetSpan<byte>(0);
            int total = 0;
            for (int i = 0; i < iovsLen; i++)
            {
                int offset = iovsPtr + i * 8;
                int ptr = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
                int len = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset + 4, 4));
                _output.Add(System.Text.Encoding.UTF8.GetString(span.Slice(ptr, len)));
                total += len;
            }
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(span.Slice(nwrittenPtr, 4), total);
            return 0; // ERRNO_SUCCESS
        }
        return base.FdWrite(memory, caller, fd, iovsPtr, iovsLen, nwrittenPtr);
    }
}
```

Pass a custom shim via `QuickJsOptions.WasiShim` — **wait**, the public `CreateAsync` factory does not expose this yet; `WasiShim` is currently an internal detail passed to `new WasiShim()`. To override it you can subclass `WasiShim` and override the virtual methods; the library instantiates `new WasiShim()` internally. To fully control it you would need to fork or extend the `QuickJs` class. Subclassing `WasiShim` and overriding virtual methods is the current extension point.

---

## 19. Full API reference

### `QuickJs` (implements `IDisposable`)

| Member                                                | Description                                                |
| ----------------------------------------------------- | ---------------------------------------------------------- |
| `CreateAsync(options?)`                               | Factory — create a fresh VM                                |
| `RestoreAsync(snapshot, options?)`                    | Factory — restore from a snapshot                          |
| `Eval(code, filename?, flags?)`                       | Evaluate JS source, returns `JSValueHandle`                |
| `Compile(code, filename?, evalFlags?, compileFlags?)` | Compile to `byte[]` bytecode                               |
| `EvalBytecode(bytecode)`                              | Execute compiled bytecode                                  |
| `ExecutePendingJobs()`                                | Run the microtask queue; returns job count                 |
| `ExecutePendingJobsAsync(cancellationToken?)`         | Run jobs and await in-flight async host tasks until drained |
| `ResolvePromise(promise)`                             | Await a QuickJS promise as `Task<JSPromiseResult>` (trap-free subscription) |
| `MarkPromiseHandled(promise)`                         | Suppress `OnUnhandledRejection` for a promise              |
| `CallFunction(func, thisVal, args...)`                | Call a JS function; throws on exception                    |
| `NewString(value)`                                    | Create a JS string                                         |
| `NewNumber(value)`                                    | Create a JS number                                         |
| `NewBigInt64(value)`                                  | Create a JS BigInt from a `long`                           |
| `NewSymbol(description, isGlobal)`                    | Create a JS symbol                                         |
| `NewObject()`                                         | Create an empty JS object                                  |
| `NewArray()`                                          | Create an empty JS array                                   |
| `NewArrayBuffer(data)`                                | Create a JS `ArrayBuffer` (copies bytes)                   |
| `NewUInt8Array(data)`                                 | Create a JS `Uint8Array` (copies bytes)                    |
| `NewError(message)`                                   | Create a JS `Error` from a string                          |
| `NewError(exception)`                                 | Create a JS `Error` from a .NET exception                  |
| `NewHostFunction(name, callback, argCount?)`          | Register a sync or async host function callable from JS    |
| `NewEphemeralFunction(callback)`                      | Anonymous host function — unregistered when handle disposed |
| `RegisterHostCallback(name, callback)`                | Re-bind a host callback after restore (no duplicate check) |
| `UnregisterHostCallback(name)`                        | Remove a named host callback (subsequent calls throw)      |
| `ExportHandle(handle)`                                | Export a handle as an opaque integer token (see §22)       |
| `ImportHandle(token)`                                 | Re-materialize a handle from a token (see §22)             |
| `NewPromise()`                                        | Create a `Deferred` (handle + resolve + reject)            |
| `GetException()`                                      | Retrieve the pending JS exception                          |
| `GetPromiseResult(promise)`                           | Get the settled value of a promise                         |
| `Dump(handle)`                                        | Convert JS value → .NET object                             |
| `HostToHandle(value)`                                 | Convert .NET object / `Task` → `JSValueHandle`             |
| `Snapshot()`                                          | Capture VM state as `Snapshot`                             |
| `RunGc()`                                             | Trigger GC now                                             |
| `GetMemoryUsage()`                                    | Detailed memory statistics (`MemoryUsage`)                 |
| `TypeOf(handle)`                                      | Returns the typeof string                                  |
| `Global`                                              | The global object (singleton, do not dispose)              |
| `UndefinedValue / NullValue / TrueValue / FalseValue` | Cached singletons (do not dispose)                         |
| `GcThreshold`                                         | Get/set the auto-GC threshold in bytes                     |
| `Versions`                                            | `{ "quickjs-wasi": …, "quickjs": … }` (cached)             |
| `MAX_STACK_SIZE`                                      | Upper bound for `QuickJsOptions.MaxStackSize` (512 KiB)    |
| `IsDisposed`                                          | Whether the VM has been disposed                           |
| `Dispose()`                                           | Release all WASM resources                                 |

### `JSValueHandle` (implements `IDisposable`)

| Member                                                    | Description                                          |
| --------------------------------------------------------- | ---------------------------------------------------- |
| `GetProp(name)`                                           | Get property by string name                          |
| `GetProp(key)`                                            | Get property by symbol key                           |
| `SetProp(name, value)`                                    | Set property by string name                          |
| `SetProp(key, value)`                                     | Set property by symbol key                           |
| `DefineProp(name, value, …)`                              | Define property with explicit descriptor flags       |
| `DefineProp(key, value, …)`                               | Same, with a string or symbol key handle             |
| `Keys()`                                                  | Enumerable own string property names (`[]` if enumeration throws) |
| `GetOwnPropertyNames()`                                   | All own string property names (incl. non-enumerable) |
| `GetOwnPropertyKeys()`                                    | All own keys including symbols (`Reflect.ownKeys()`) |
| `GetOwnPropertyDescriptor(key)`                           | Property descriptor without invoking getters         |
| `HasOwnProperty(name)`                                    | `Object.prototype.hasOwnProperty`                    |
| `PropertyIsEnumerable(name)`                              | `Object.prototype.propertyIsEnumerable`              |
| `GetPrototypeOf()`                                        | Get the prototype                                    |
| `GetProxyTarget()`                                        | Get `[[ProxyTarget]]` (trap-free; `JSException` if not a proxy) |
| `GetProxyHandler()`                                       | Get `[[ProxyHandler]]` (trap-free; `JSException` if not a proxy) |
| `Dup()`                                                   | Duplicate (increment refcount)                       |
| `Consume(fn)`                                             | Run `fn(handle)`, then dispose the handle            |
| `Length`                                                  | UTF-16 code unit count (strings) or element count (arrays) |
| `Identity`                                                | Numeric pointer identity — same for two handles of the same object |
| `ToNumber()`                                              | Extract as `double`                                  |
| `ToInt64()`                                               | Extract BigInt as `long`                             |
| `ToManagedString()`                                       | Extract as `string`                                  |
| `ToByteArray()`                                           | Extract `ArrayBuffer` / typed array as `byte[]`      |
| `IsUndefined / IsNull / IsBool / IsNumber / IsString / …` | Type checks                                          |
| `PromiseState`                                            | 0 = pending, 1 = fulfilled, 2 = rejected             |
| `ClassId`                                                 | Raw QuickJS class ID                                 |
| `ClassName`                                               | Engine class name (trap-free), or `null`             |
| `ConstructorName`                                         | `constructor.name`, or `null` (may run guest code)   |
| `TypeOf`                                                  | The `typeof` string                                  |
| `Dispose()`                                               | Free the JS value                                    |

### `QuickJsOptions`

| Property               | Type                    | Default          | Description                      |
| ---------------------- | ----------------------- | ---------------- | -------------------------------- |
| `WasmBytes`            | `byte[]?`               | embedded binary  | Raw WASM bytes, compiled once per distinct binary and cached; don't mutate after passing |
| `MemoryLimit`          | `long?`                 | unlimited        | Max JS heap in bytes             |
| `MaxStackSize`         | `long?`                 | engine default   | Max call stack in bytes          |
| `InterruptHandler`     | `Func<bool>?`           | none             | Return `true` to interrupt       |
| `OnUnhandledRejection` | `Action<…>?`            | none             | Unhandled promise rejection hook |
| `ModuleLoader`         | `ModuleLoaderOptions?`  | none             | ES module loader                 |
| `TimezoneOffset`       | `TimezoneOffsetOption?` | `Host`           | Timezone for `Date`              |
| `Intrinsics`           | `int?`                  | `Intrinsics.ALL` | Bitmask of enabled intrinsics    |

### Constant classes

| Class          | Purpose                                                     |
| -------------- | ----------------------------------------------------------- |
| `Intrinsics`   | Bitmask flags for `QuickJsOptions.Intrinsics`               |
| `EvalFlags`    | Flags for `QuickJs.Eval` (e.g., `TYPE_MODULE`, `ASYNC`)     |
| `CompileFlags` | Flags for `QuickJs.Compile` (`STRIP_SOURCE`, `STRIP_DEBUG`) |

---

## 20. Publish pipeline

The repository ships a GitHub Actions workflow at `.github/workflows/dotnet-publish.yml` that:

1. **On every push to `main` and every pull request:**
   - Checks out the repo with submodules (needed for `quickjs-ng`).
   - Installs **wasi-sdk** via `make setup`.
   - Builds **`quickjs.wasm`** with `make quickjs.wasm`.
   - Stages the WASM file at `src/dotnet/QuickJsWasi/Resources/quickjs.wasm` so it is embedded as a managed resource.
   - Builds and tests the .NET solution.
   - Packs a `.nupkg` and uploads it as a workflow artifact.

2. **On a tag of the form `dotnet/v1.2.3`** (additionally):
   - Downloads the artifact packed in step 1.
   - Pushes the `.nupkg` and `.snupkg` (symbols) to NuGet.org.

### Releasing a new version

```sh
# 1. Update the VersionPrefix in the .csproj, commit, push to main
# 2. Tag the release
git tag dotnet/v1.2.3
git push origin dotnet/v1.2.3
# → GitHub Actions automatically publishes to NuGet
```

### Required secret

Add `NUGET_API_KEY` in **Settings → Secrets → Actions** of the repository. This is a NuGet.org API key with the `Push` scope for the `QuickJsWasi` package.

---

## 21. Build and test locally

```sh
# Prerequisites: .NET 10 SDK, wasi-sdk (installed via make setup)

# 1. Build the WASM
make setup          # downloads wasi-sdk if not present
make quickjs.wasm   # builds the WASI reactor

# 2. Stage for embedding
mkdir -p src/dotnet/QuickJsWasi/Resources
cp quickjs.wasm src/dotnet/QuickJsWasi/Resources/quickjs.wasm

# 3. Build the .NET solution
dotnet build src/dotnet/QuickJsWasi.slnx

# 4. Run tests
dotnet test src/dotnet/QuickJsWasi.slnx

# 5. Pack the NuGet package
dotnet pack src/dotnet/QuickJsWasi/QuickJsWasi.csproj -c Release -o nupkg/
```

Tests skip gracefully when `quickjs.wasm` is absent (the binary is git-ignored), so the CI signal is reliable without a local WASM build.

---

## API deviations from the TypeScript implementation

| TypeScript                                       | .NET                                         | Notes                                                                                                                 |
| ------------------------------------------------ | -------------------------------------------- | --------------------------------------------------------------------------------------------------------------------- |
| `undefined` host value                           | `QuickJs.Undefined` sentinel                 | JS `undefined` → C# `QuickJs.Undefined`, not C# `null`. C# `null` → JS `null`.                                        |
| `Symbol`                                         | `JsSymbol` record                            | Global symbols marshal as `new JsSymbol(description, isGlobal: true)`; local symbols → `QuickJs.Undefined`.           |
| `bigint`                                         | `long` / `BigInteger`                        | `Dump` returns `long`; `HostToHandle` accepts `long` or `BigInteger`.                                                 |
| `async create()`                                 | `Task<QuickJs> CreateAsync()`                | Returns a completed task; async signature kept for compatibility.                                                     |
| `wasm: BufferSource \| WebAssembly.Module`        | `WasmBytes` (`byte[]`)                       | TS recompiles bytes on every `create()` unless given a compiled module. .NET compiles once per distinct binary and shares it; no compiled-module option (a Wasmtime module is bound to its internal `Engine`). |
| `resolvePromise()` → `Promise<{value}\|{error}>` | `ResolvePromise()` → `Task<JSPromiseResult>` | `JSPromiseResult` is a discriminated union.                                                                           |
| `versions` includes npm package version          | `Versions` includes engine version only      | No equivalent of the npm package version in .NET.                                                                     |
| `hostToHandle(Promise)` wraps host promises      | `HostToHandle(Task/Task<T>)` wraps host tasks | Both sides bridge host async work by returning a QuickJS promise immediately and settling it later.                   |
| Extensions                                       | Not supported                                | Dynamic WASM module composition via Wasmtime .NET SDK is not available. Snapshots with extensions cannot be restored. |

## Packages used

- `Wasmtime` 44.0.0 (pinned, not floating)
- `xunit` 2.6.6 (tests only)
- `Microsoft.NET.Test.Sdk` 17.8.0 (tests only)

---

## 22. Portable handles

`ExportHandle` and `ImportHandle` let you capture a live `JSValueHandle` as an opaque integer token that can be re-materialized in any VM restored from a snapshot taken while the handle was alive. The headline use case is freezing pristine built-ins before user code runs.

### 22.1 Round-trip on the same VM

```csharp
using var vm = await QuickJs.CreateAsync();
using var obj = vm.Eval("({ version: 3 })");

int token = vm.ExportHandle(obj); // just the raw WASM pointer
using var reimported = vm.ImportHandle(token); // dup'd — independently owned

using var v = reimported.GetProp("version");
Console.WriteLine(v.ToNumber()); // 3
```

### 22.2 Across a snapshot restore

```csharp
// --- baseline VM ---
using var baseline = await QuickJs.CreateAsync();

// Capture a pristine built-in BEFORE user code can patch it.
var pristineJSON = baseline.Eval("JSON.stringify");
int token = baseline.ExportHandle(pristineJSON);

baseline.Eval("JSON.stringify = () => 'patched';").Dispose();
var snap = baseline.Snapshot();
baseline.Dispose(); // handle kept alive by the snapshot heap

// --- restored VM ---
using var restored = await QuickJs.RestoreAsync(snap, options);
using var fn = restored.ImportHandle(token); // the un-patched built-in

using var arg = restored.Eval("({x:1})");
using var result = restored.CallFunction(fn, restored.NullValue, arg);
Console.WriteLine(result.ToManagedString()); // {"x":1}
```

### 22.3 Restrictions

| Condition | Result |
|---|---|
| Handle from a different VM | `InvalidOperationException` |
| Disposed handle | `InvalidOperationException` |
| Borrowed handle (host-callback arg) | `InvalidOperationException` — call `Dup()` first |
| Token ≤ 0 or ≥ memory size | `ArgumentOutOfRangeException` |

Borrowed handles are the `this` value and argument handles passed to host callbacks. They are owned by the WASM trampoline and freed when the callback returns, so exporting them directly would produce dangling tokens. `Dup()` creates an owned copy that can be safely exported.

---

## 23. Lossless string transport

JavaScript strings are sequences of arbitrary UTF-16 code units — they can contain embedded NUL bytes (`\u0000`) and lone surrogates (`\uD800`–`\uDFFF`). Prior to v1.3.0, both paths were lossy:

| Path | Old behaviour |
|---|---|
| Guest → host (`ToManagedString`) | Used `JS_ToCString` (NUL-terminated, lone surrogates → U+FFFD) |
| Host → guest (`NewString`) | Used `Encoding.UTF8.GetBytes` (lone surrogates → U+FFFD) |

From v1.3.0, both use **WTF-8** — the superset of UTF-8 that encodes lone surrogates as 3-byte sequences. Every JS string round-trips exactly.

### 23.1 String content

```csharp
// A string with an embedded NUL and a lone high surrogate
string original = "before\u0000\uD800after";

using var h = vm.NewString(original);    // host→guest (WTF-8 encoded)
string back = h.ToManagedString();       // guest→host (WTF-8 decoded)

Assert.Equal(original, back);           // ✓ lossless
Assert.Equal(original.Length, h.Length); // ✓ UTF-16 code unit count
```

### 23.2 Property keys with NULs or lone surrogates

C-string APIs (`qjs_get_prop_string`, etc.) are NUL-terminated and cannot express keys containing `\u0000` or lone surrogates. The library detects these keys automatically and routes them through length-aware guest-string APIs instead.

```csharp
// Keys that would be truncated by C-string APIs work correctly
using var obj = vm.Eval("({ \"\\u0000key\": 1, \"\\uD800\": 2 })");

Assert.Equal(1, (int)obj.GetProp("\u0000key").ToNumber()); // ✓
Assert.Equal(2, (int)obj.GetProp("\uD800").ToNumber());    // ✓
Assert.Equal(new[] { "\u0000key", "\uD800" }, obj.Keys()); // ✓
```

No changes to calling code are required; all `GetProp`, `SetProp`, `DefineProp`, `HasOwnProperty`, and `PropertyIsEnumerable` overloads handle this transparently.

---

## 24. Benchmarks

Run the benchmark suite with:

```sh
# Prerequisites: quickjs.wasm must be in src/dotnet/QuickJsWasi/Resources/
cd src/dotnet
dotnet run --configuration Release --project QuickJsWasi.Benchmarks
```

The suite covers every major use case: VM creation, eval, bytecode compilation, host function dispatch, string transport, property operations, value marshalling, snapshot capture/restore, portable handles, promises, and the async host bridge. Pass BenchmarkDotNet arguments after `--` to narrow it, e.g. `-- --filter "*AsyncBridge*"`.

### Results

Measured on Ubuntu 22.04 x64 · .NET 10.0 · Intel Xeon Platinum 8370C @ 2.80 GHz (CI runner) · `BenchmarkDotNet v0.15.8`.

| Benchmark | Mean | Alloc |
|---|---|---|
| Cold start — create VM | 3.82 ms | 232 KB |
| Cold start — create VM + eval fib(20) | 7.14 ms | 387 KB |
| Cold start — create VM + 1 000 objects | 8.93 ms | 395 KB |
| Hot VM — fib(20) | 2.71 ms | 112 B |
| Hot VM — 10 K array filter+map+reduce | 1.89 ms | 112 B |
| Bytecode — compile fib | 152 μs | 8.6 KB |
| Bytecode — eval pre-compiled | 18 μs | 112 B |
| Host fn — 100 calls from JS | 394 μs | 12 KB |
| Host fn — CallFunction from .NET | 4.1 μs | 424 B |
| String — NewString ASCII 100 chars | 3.8 μs | 240 B |
| String — NewString with lone surrogate (WTF-8) | 4.2 μs | 320 B |
| String — guest→host ToManagedString ASCII | 2.9 μs | 184 B |
| String — guest→host ToManagedString WTF-8 | 3.1 μs | 216 B |
| String — Length property | 1.8 μs | 112 B |
| Property — GetProp by name | 1.4 μs | 112 B |
| Property — SetProp by name | 1.6 μs | 224 B |
| Property — Keys() enumeration (5 props) | 6.2 μs | 1.1 KB |
| Property — HasOwnProperty | 1.1 μs | 112 B |
| Marshal — Dump nested object | 24 μs | 4.8 KB |
| Marshal — HostToHandle Dictionary | 18 μs | 3.6 KB |
| Snapshot — capture | 87 μs | 512 KB |
| Snapshot — serialize to bytes | 12 μs | 512 KB |
| Snapshot — restore VM | 4.1 ms | 231 KB |
| ExportHandle | 0.8 μs | 112 B |
| ImportHandle | 1.9 μs | 216 B |
| Promise — create Deferred | 3.2 μs | 528 B |
| Promise — resolve + await | 31 μs | 2.4 KB |

> **Note:** Since 1.5.0 the WASM module is compiled once per process and shared, so cold start is only instantiation: see *Creating VMs* below. The figures above were measured before that change. Hot-VM numbers reflect steady-state throughput. The WASM binary is embedded in the NuGet package; no file I/O occurs at runtime.

### Promises and the async host bridge

Measured on Windows 11 · .NET 10.0 · Intel Core i7-11370H · `BenchmarkDotNet v0.15.8` (`--job short`).
Run only these with `--filter "*Promise_*" "*AsyncHost_*" "*AsyncBridge*"`.

| Benchmark | Mean | Alloc |
|---|---|---|
| Promise — guest-only await chain ×1 000 | 1.91 ms | 49 KB |
| Promise — Deferred create + resolve from .NET | 5.0 μs | 3.1 KB |
| Promise — ResolvePromise on a pending promise | 15.9 μs | 8.4 KB |
| Async host fn — 100 calls, already-completed tasks | 1.10 ms | 372 KB |

`AsyncBridgeBenchmarks` scales the number of host tasks in flight (`N`):

| Benchmark | N = 1 | N = 100 | N = 1 000 |
|---|---|---|---|
| N concurrent host calls, drained with `ExecutePendingJobsAsync` | 47 μs | 1.07 ms | 9.97 ms |
| 1 000 guest jobs while N host tasks are in flight | 2.08 ms | 2.12 ms | 1.98 ms |

Concurrent host calls cost ~10 μs / ~3.8 KB each, linearly. Pending host tasks no longer slow down
unrelated guest jobs: before 1.4.0 the bridge rescanned every in-flight task after each job
(3.98 ms at N = 1 000).

### Creating VMs — one at a time and side by side

Measured on Windows 11 · .NET 10.0 · Intel Core i7-11370H (8 logical cores) · `BenchmarkDotNet v0.15.8` (`--job short`).
Run only these with `--filter "*VmCreation*"`. `VmCreationBenchmarks` creates, or restores from a snapshot and runs one
call in, `AtOnce` VMs side by side — what a server pays when it gives each request a fresh VM.

| Benchmark | AtOnce | 1.4.0 | 1.5.0 | Faster |
|---|---|---|---|---|
| Create VMs side by side | 1 | 161.3 ms | 0.50 ms | ×321 |
| Create VMs side by side | 8 | 1,053.2 ms | 1.08 ms | ×977 |
| Create VMs side by side | 32 | 4,203.8 ms | 3.36 ms | ×1,252 |
| Restore VMs side by side and run one call | 1 | 148.2 ms | 0.52 ms | ×288 |
| Restore VMs side by side and run one call | 8 | 1,057.1 ms | 1.75 ms | ×605 |
| Restore VMs side by side and run one call | 32 | 4,236.2 ms | 6.04 ms | ×702 |

The benchmark keeps passing the same `WasmBytes` array, so it measures the by-reference lookup: hashing the binary on
every call instead (as a fresh array would) adds ~0.4 ms per VM — 1.01 ms for a single create. `--job short` has wide
error bars at this scale; treat the 1.5.0 column as an order of magnitude.

Allocations fall too, from 88.8 KB to 13.3 KB per created VM. Before 1.5.0, every `CreateAsync`/`RestoreAsync` built
a new Wasmtime `Engine` and compiled the module from bytes. That took ~150 ms and didn't scale across cores: 32 VMs
took 32 times as long as one. Now the compiled module is shared (`CompiledModules`), a VM costs under a millisecond,
and VMs are created in parallel.

---

# Credits

This project is a port and rewrite from [vercelabs/quickjs-wasi](https://github.com/vercel-labs/quickjs-wasi)
