# TypeScript → .NET parity

The TypeScript library (`src/index.ts`, `src/wasi-shim.ts`, `src/extensions.ts`, `test/*.test.ts`) is the
reference implementation. This document tracks how the .NET host (`src/dotnet/QuickJsWasi`) matches it.

- **Reference:** upstream `quickjs-wasi` 3.7.1 (quickjs-ng v0.18.0). **.NET package:** 1.6.0.
- **Status keys:** ✅ ported · ⚠️ ported, behaves differently · ❌ missing · ➕ .NET-only.
- When you port an upstream change, update the matching row and the [upstream sync log](#upstream-sync-log).

## Open gaps

| # | Gap | TS | .NET | Status |
|---|---|---|---|---|
| 7 | Extensions and WASI overrides | `extensions` option, `loadExtension`/`restoreExtensions`; `wasi` option | No extension loading (dylink parsing, memory/table bases, `qjs_ext_*_init`). `RestoreAsync` rejects snapshots that have extensions. `WasiShim` is hard-coded (subclassing isn't reachable from options). Needs its own port. | ❌ |
| 11 | `getGlobal()` … `getFalse()` methods | Methods alongside the cached getters | Only the `Global` / `UndefinedValue` / … properties | ❌ by design: the properties cover it |

Gap numbers are kept stable so commits and issues can refer to them.

### Resolved in 1.6.0 (upstream 3.6.4–3.7.1)

Tests are in `ConstructionFailureTests`, `ConstrainedSnapshotTests`, `FaultInjectionTests`, `FallbackResultTests`, `HostPromiseLifecycleTests`, `BigIntTests` and `AllocatedSizeTests`.

- **Mocked failures:** upstream tests that mock with `vi.spyOn` use `NativeExports.Interceptor`, an internal test-only hook that can fail or redirect a single wasm export call.
- **Snapshot memory layouts:** upstream hard-codes limits and filler counts measured for the TS host (227185 bytes, 22/23 shapes). `ConstrainedSnapshotTests` measures them for this host instead: it finds the fewest fillers that make a construction fail with no headroom, then binary-searches the largest failing limit.

| Upstream | Fix |
|---|---|
| #58 | `NewString` / `NewObject` / `NewArray` / `NewSymbol` / `NewArrayBuffer` / `NewUInt8Array` / `NewBigInt64` / `NewError` throw `JSException` instead of returning an exception handle. `HostToHandle` checks index writes and releases a partially built array, dictionary or POCO. A `JSException` escapes the `WithScope` it was thrown in. Host callbacks and module loaders forward a live `JSException` of the VM as its original guest value (a duplicate, so the caller's handle stays usable); a disposed one becomes a new `Error` with its cached `name`/`message`; if building that `Error` runs out of memory, the OOM is thrown instead. The `qjs_throw` result box is now freed (it leaked before). |
| #59 | Callback-name encoding failure raises the native exception (C only, via the rebuilt `quickjs.wasm`). |
| #60 | Host functions (`NewHostFunction`, `NewEphemeralFunction`, internal callbacks) register their callback only after native construction succeeds. Successful construction keeps an earlier pending exception. `PromiseThenRaw` throws on failure. `Deferred.Settled` and `ResolvePromise` roll back a failed subscription; `Settled` caches only a successful one. |
| #61 | `NewPromise` throws before reading or owning resolver outputs (one 8-byte scratch buffer). Its private resolvers are not tracked by an enclosing `WithScope`, so the promise can be settled after the scope closes (before, they were freed at scope exit). |
| #62 | `Deferred.Resolve`/`Reject` surface a throwing resolver as a `JSException` (via `CallFunction`, not `CallFunctionRaw`) and still release both resolvers. |
| #63 | `Dispose` faults every pending `ResolvePromise` / `Settled` task with `ObjectDisposedException`, and later results are released. A task result that cannot be converted (e.g. OOM) rejects the guest promise with that failure instead of leaving it pending. `ResolvePromise` results are not tracked by an enclosing `WithScope`. `ExecutePendingJobs` throws the job's original exception (already the case in .NET), and throws `ObjectDisposedException` if converting a task result disposed the VM. If reading an exception's fields fails, the taken exception value is released. |
| #65 | quickjs-ng v0.18.0: out-of-memory errors are uncatchable by guest code. |
| #67 | `GetAllocatedSize()` (constant-time) and `MemoryUsage.AllocatedSize`. |
| #69 | `NewBigInt(BigInteger)` and `ToBigInteger()` are exact beyond 64 bits; `HostToHandle(BigInteger)` no longer throws `OverflowException`; `Dump` returns a `BigInteger` for a BigInt outside the `long` range. `Identity` is 0 for doubles (C fix). |

**Intentional .NET difference (#63):** the .NET bridge settles host tasks synchronously inside `ExecutePendingJobs[Async]`, so a failure while settling (a throwing resolver, or a failed error conversion) propagates to that caller as an exception; the VM is not terminated. TS settles from detached host-Promise reactions, so it terminates the VM and rejects its observers instead.

### Resolved in 1.4.0

Tests are in `QuickJsWasi.Tests/ParityTests.cs` unless noted.

| # | Gap | Fix |
|---|---|---|
| 1 | `TimezoneOffsetOption.Host` was always UTC | Uses `TimeZoneInfo.Local.GetUtcOffset(...)`, so it's DST-aware. **Behavior change:** the default VM now uses the host timezone, as in TS. Removed the `actual == 0` escape from `Timezone_HostOffset`. |
| 2 | `ResolvePromise` subscribed via guest-visible `Promise.prototype.then` | Subscribes via `qjs_promise_then` (`PromiseThenRaw`), so patched `then` / `Symbol.species` are never consulted. Ported test: "cannot be intercepted by patching". |
| 3 | Missing exception checks | `GetProxyTarget` / `GetProxyHandler` throw `JSException`; `Keys()` returns `[]`; `Dump` of an object whose enumeration throws returns an empty dictionary. |
| 4 | `HasOwnProperty` / `PropertyIsEnumerable` read errors as `true` | Compare `== 1`, so an error reads as `false`. |
| 5 | `Deferred.Settled` completed when the host called `Resolve`/`Reject` | Lazily subscribes to the guest promise (trap-free) and completes when it actually settles. |
| 6 | Missing APIs | Added `ClassName`, `ConstructorName`, `TypeOf` (handle property), `Consume`, `MarkPromiseHandled`, `DefineProp(JSValueHandle key, …)`, `QuickJs.MAX_STACK_SIZE` with `MaxStackSize` validation (`ArgumentOutOfRangeException`). |
| 8 | `ToByteArray` left a pending TypeError on typed arrays | Checks `IsArrayBuffer` first; an empty `ArrayBuffer` returns `[]`. |
| 9 | Inconsistent disposed-VM guarding | Public `QuickJs` members throw `ObjectDisposedException` after `Dispose()`. |
| 10 | `Versions` had no package key and wasn't cached | Adds `quickjs-wasi` (the .NET package version) and caches the dictionary. |

**Intentional .NET differences (no action needed):**
- Errors use idiomatic .NET exception types where TS throws a plain `Error`. For example, `Compile` and `ExecutePendingJobs` throw `JSException`, and invalid arguments throw `InvalidOperationException` / `ArgumentOutOfRangeException`.
- `SetProp` and `DefineProp` throw `JSException` on failure, where TS silently ignores the result.
- A host callback that throws a `JSException` rethrows the original guest value. TS re-wraps it as a new Error.
- `NewError(Exception)` sets `name` to the .NET type name.
- The compiled module and its `Engine` are shared by every VM of the process (1.5.0, `CompiledModules`). TS does the same only when the caller passes a `WebAssembly.Module`. Isolation is unchanged: each VM still has its own `Store`, linear memory, imports and limits. Compiled modules are never evicted.

## Public API

### `QuickJS` → `QuickJs`

| TS | .NET | Status |
|---|---|---|
| `create` / `restore` | `CreateAsync` / `RestoreAsync` | ⚠️ `QuickJsOptions` only; falls back to the embedded wasm. Restore rejects extensions. Reuses the process-wide compiled module (see `wasm`). |
| `serializeSnapshot` / `deserializeSnapshot` | `Snapshot.Serialize` / `Snapshot.Deserialize` | ✅ Same binary format (v1/v2) |
| `versions` | `Versions` | ✅ `quickjs-wasi` + `quickjs`, cached (no extension versions, Gap 7) |
| `global` / `undefined` / `null` / `true` / `false` | `Global` / `UndefinedValue` / `NullValue` / `TrueValue` / `FalseValue` | ✅ (created eagerly) |
| `getGlobal()` … `getFalse()` | — | ❌ by design (Gap 11): use the properties |
| `evalCode` / `compile` / `evalBytecode` | `Eval` / `Compile` / `EvalBytecode` | ✅ |
| `executePendingJobs` | `ExecutePendingJobs` | ⚠️ Also delivers completed async host tasks |
| — | `ExecutePendingJobsAsync(CancellationToken)` | ➕ Awaits in-flight async host tasks until drained |
| `runGC` / `gcThreshold` / `getMemoryUsage` | `RunGc` / `GcThreshold` / `GetMemoryUsage` | ✅ (no disposed check) |
| `getAllocatedSize` | `GetAllocatedSize` (`long`) | ✅ |
| `newString` / `newNumber` / `newObject` / `newArray` | same | ✅ |
| `newBigInt(bigint)` | `NewBigInt(BigInteger)` (+ `NewBigInt64(long)`) | ✅ Exact for any size |
| `newSymbolFor` | `NewSymbol(desc, isGlobal)` | ✅ ➕ (local symbols too) |
| `newArrayBuffer` / `newUint8Array` | `NewArrayBuffer` / `NewUInt8Array` | ✅ |
| `newFunction` | `NewHostFunction` (+ async overloads ➕) | ✅ |
| `newEphemeralFunction` / `registerHostCallback` / `unregisterHostCallback` | same (+ async overloads ➕) | ✅ |
| `withScope` | `WithScope<T>` | ✅ |
| `exportHandle` / `importHandle` | same | ✅ |
| `newPromise` → `Deferred` | `NewPromise` → `Deferred` | ✅ |
| `resolvePromise` | `ResolvePromise` → `Task<JSPromiseResult>` | ✅ Trap-free (`qjs_promise_then`) |
| `markPromiseHandled` | `MarkPromiseHandled` | ✅ |
| `callFunction` / `construct` | `CallFunction` / `Construct` | ✅ |
| `setProp` / `defineProp` / `getProp` (on the VM) | instance methods on `JSValueHandle` | ✅ (string or handle keys) |
| `getException` | `GetException` (+ `GetPromiseResult` ➕) | ✅ |
| `newError` | `NewError(Exception)` / `NewError(string)` | ⚠️ `name` is the .NET type name |
| `typeof` / `dump` / `hostToHandle` | `TypeOf` / `Dump` / `HostToHandle` (+ `Task` overloads ➕) | ⚠️ See [Marshalling](#marshalling) |
| `snapshot` / `dispose` | `Snapshot()` / `Dispose()` | ✅ (no extensions in snapshot) |

### `JSValueHandle`

| TS | .NET | Status |
|---|---|---|
| 22 `is*` brand getters, `identity`, `toBoolean`, `classId`, `promiseState`, `dup`, `dispose`, `disposed` | same | ✅ (`IsException`, `ToBool` ➕) |
| `className` / `constructorName` / `typeof` / `consume` | `ClassName` / `ConstructorName` / `TypeOf` / `Consume` | ✅ (`null` instead of `undefined`) |
| `length` | `Length` (`int`) | ✅ |
| `keys()` | `Keys()` | ✅ |
| `getOwnPropertyNames` / `getOwnPropertyKeys` / `getOwnPropertyDescriptor` | same | ✅ (`null` instead of `undefined`) |
| `hasOwnProperty` / `propertyIsEnumerable` | same | ✅ |
| `getPrototypeOf` | same | ✅ |
| `getProxyTarget` / `getProxyHandler` | same | ✅ |
| `getProp` / `setProp` / `defineProp` | same | ✅ |
| `toNumber` / `toBigInt` / `toArrayBuffer` / `toUint8Array` / `toString` | `ToNumber` / `ToBigInteger` (+ `ToInt64`) / `ToByteArray` / `ToManagedString` | ✅ |

### Other types and constants

| TS | .NET | Status |
|---|---|---|
| `JSException` | `JSException` | ✅ (`Handle`, `Name`, `JsStack`; `StackTrace` returns the JS stack) |
| `Deferred` | `Deferred` | ✅ Settle-once, release-both-resolvers (upstream #56); `Settled` tracks the guest promise |
| `HandleScope`, `JSOwnPropertyDescriptor`, `MemoryUsage`, `Snapshot`, `SnapshotExtension` | same | ✅ |
| `EvalFlags`, `CompileFlags`, `Intrinsics` | same | ✅ |
| `MAX_STACK_SIZE` | `QuickJs.MAX_STACK_SIZE` | ✅ |
| `JSPropertyDescriptor` | bool parameters on `DefineProp` | ⚠️ |
| `ExtensionDescriptor`, `LoadedExtension`, `WasiOptions`, … | — | ❌ Gap 7 |

### `QuickJSOptions` → `QuickJsOptions`

| Option | .NET | Status |
|---|---|---|
| `wasm` | `WasmBytes` | ⚠️ `byte[]` only; embedded fallback. Since 1.5.0 compiled once per distinct binary (SHA-256 of the content, plus a by-reference lookup per array) and shared by every VM; TS recompiles bytes per `create()` unless given a `WebAssembly.Module`. No compiled-module option: a Wasmtime `Module` is bound to its `Engine`, which is internal (`CompiledModules`). |
| `memoryLimit` / `interruptHandler` / `onUnhandledRejection` / `moduleLoader` / `intrinsics` | same | ✅ |
| `maxStackSize` | `MaxStackSize` | ✅ Range-checked (`ArgumentOutOfRangeException` instead of `RangeError`) |
| `timezoneOffset` | `TimezoneOffset` (`Host` / `Fixed` / `Callback`) | ✅ |
| `wasi` / `extensions` | — | ❌ Gap 7 |

## WASM exports

- `c/interface.c` exports 108 `qjs_*` / `wasm_*` functions.
- `Interop/NativeExports.cs` wraps all of them, plus `_initialize`. No wrapper calls an export that doesn't exist.
- Wrappers that nothing in the library calls: `Destroy`, `GetString`, `TypeOf` (TS doesn't use these either) and `IsUncatchableError` (TS uses it only to keep a VM alive after an interrupted automatic settlement, which .NET doesn't need: see #63 above).
- Host imports (`env.host_*`, WASI) are all defined. .NET also defines `proc_exit` (unused).
- A missing export throws `InvalidOperationException` naming the stale `quickjs.wasm`. Rebuild it with `make quickjs.wasm`; on Windows, run `make setup` first.

## WASI shim and timezone

| Function | TS | .NET |
|---|---|---|
| `clock_time_get` | Realtime ms for ids 0/1; other ids `NOSYS` | Monotonic `Stopwatch` for id 1; realtime otherwise ⚠️ |
| `fd_write`, `fd_fdstat_get`, `fd_close`, `fd_seek`, `random_get` | — | ✅ |
| User override (`wasi` option) | ✅ | ❌ |
| Timezone `'host'` | Real local offset | ✅ Real local offset, DST-aware |

## Marshalling

| Case | TS `dump` / `hostToHandle` | .NET `Dump` / `HostToHandle` |
|---|---|---|
| `undefined` | `undefined` | `QuickJs.Undefined` sentinel |
| Global / local symbol | `Symbol.for` / `undefined` | `JsSymbol` / `Undefined` |
| Typed arrays | Matching typed array | `byte[]` |
| BigInt | `bigint` | `long`, or `BigInteger` beyond 64 bits (a host `long` or `BigInteger` becomes a JS BigInt) |
| Error | `Error` | `System.Exception` (`Source` = name, `Data["stack"]`). A host `Exception` passed to `HostToHandle` is reflected as a plain object. |
| Promise / Task | Auto-runs jobs on settle | Bridged; delivered by `ExecutePendingJobs[Async]` |
| Objects | Plain objects | `IDictionary` and POCOs (reflection) |
| Cycles in `HostToHandle` | Not handled | Not handled |

## Tests

Mapping of `test/*.test.ts` to `src/dotnet/QuickJsWasi.Tests`:

| Area | .NET coverage |
|---|---|
| lossless-strings, portable-handles, promise-retention, eval "module completion" | ✅ full (`LosslessStringTests`, `PortableHandleTests`, `PromiseRetentionTests`, `ModuleCompletionTests`) |
| eval, functions, handle-lifetime, introspection, values, promises, snapshot, limits, symbols, bytecode, binary | Partial (core paths only) |
| construction-failures, function-/promise-construction-failures, host-promise-lifecycle, allocated-size, values (wide BigInt), introspection (double identity), limits (uncatchable OOM) | ✅ Ported, adapted to the .NET bridge (`ConstructionFailureTests`, `ConstrainedSnapshotTests`, `FaultInjectionTests`, `FallbackResultTests`, `HostPromiseLifecycleTests`, `BigIntTests`, `AllocatedSizeTests`). Not portable: TS-only mechanics (`queueMicrotask` staging, detached host-Promise reactions, the VM-wide `_ownedHandles` set). Differences: `ToManagedString` reads a failing coercion as `""` (TS `"<null>"`), and `ToByteArray` reads a detached `ArrayBuffer` as empty (TS throws). |
| Parity fixes (promises interception, `markPromiseHandled`, proxy introspection, className, timezone host/fixed/callback, `maxStackSize` range, versions) | ✅ `ParityTests` |
| memory-growth, promise-rejection (`onUnhandledRejection` cases), gc, gc-threshold edge cases, module-loader (13 of 14), intrinsics (17 of 18), base64, wasi | ❌ Not ported; portable without new APIs, except the `wasi` option |
| extensions, crypto, encoding, headers, structured-clone, wpt-*, devalue-round-trip | ❌ Need extension support (Gap 7) |
| Async host bridge, `ExecutePendingJobsAsync`, `HostToHandle(Task)`, POCO marshalling | ➕ .NET-only |

## Upstream sync log

| Upstream | Change | .NET |
|---|---|---|
| #51 `066475d` | MIT license notice in the package | `LICENSE` packed into the nupkg |
| #50 `93a7b0b` | Settled module evaluation exposes the namespace without running jobs | Via the rebuilt `quickjs.wasm`; `ModuleCompletionTests` |
| #53 `1f38685` | quickjs-ng v0.17.0 | Via the rebuilt `quickjs.wasm` |
| #56 `2d87476` | `Deferred` releases both resolvers; settle-once | `Deferred.Settle`; `PromiseRetentionTests` |
| #58 `5adbf50` | Propagate guest failures during host data conversion | 1.6.0, see above |
| #59 `c9cbb11` | Preserve exceptions when callback-name encoding fails | Via the rebuilt `quickjs.wasm` |
| #60 `9c659ce` | Transactional host function construction | 1.6.0, see above |
| #61 `1de024c` | Reject failed Promise capability construction | 1.6.0, see above |
| #62 `6596aea` | Surface Deferred resolver failures | 1.6.0, see above |
| #63 `6380a3b` | Own asynchronous host Promise failures | 1.6.0, adapted (see above) |
| #65 `13c0813` | quickjs-ng v0.18.0 (uncatchable OOM) | Via the rebuilt `quickjs.wasm`; `AllocatedSizeTests.OutOfMemoryIsUncatchableByGuestCode` |
| #67 `1acb242` | `getAllocatedSize()` | `GetAllocatedSize`, `MemoryUsage.AllocatedSize` |
| #69 `c65c5a3` | `identity` is 0 for doubles; exact BigInt beyond int64 | `NewBigInt`, `ToBigInteger`; `BigIntTests` |
