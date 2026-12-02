using Wasmtime;

namespace QuickJsWasi.Interop;

internal sealed class HostCallDispatcher
{
    private readonly QuickJs _vm;

    public HostCallDispatcher(QuickJs vm)
    {
        _vm = vm;
    }

    public int Invoke(Caller caller, int namePtr, int nameLen, int thisPtr, int argc, int argvPtr)
    {
        var memory = caller.GetMemory("memory") ?? _vm.Exports.Memory;
        var name = WasmMemoryAccessor.ReadUtf8(memory, namePtr, nameLen);
        if (!_vm.TryGetHostCallback(name, out var callback))
        {
            // Throw inside the guest, as the docs promise: NewEphemeralFunction says
            // "calling it after the handle is disposed throws, because the callback
            // is gone" and UnregisterHostCallback says "any QuickJS function still
            // referencing the name will throw when called".
            // Silently returning undefined masked real bugs — a snapshot-restored VM
            // calling a host function never re-registered would return undefined
            // instead of failing loud.
            return _vm.ThrowHostException(new Exception(
                $"Host callback \"{name}\" is not registered: it was unregistered, " +
                "its ephemeral function handle was disposed, or it was never " +
                "re-registered after a snapshot restore."));
        }

        using var thisHandle = new JSValueHandle(_vm, thisPtr, ownsValue: false, isBorrowed: true);
        var args = new JSValueHandle[argc];
        try
        {
            for (var i = 0; i < argc; i++)
            {
                var ptr = WasmMemoryAccessor.ReadInt32(memory, argvPtr + (i * 4));
                args[i] = new JSValueHandle(_vm, ptr, ownsValue: false, isBorrowed: true);
            }

            var result = callback(thisHandle, args);
            return _vm.Exports.DupValue((result ?? _vm.UndefinedValue).Ptr);
        }
        catch (Exception ex)
        {
            // A live JSException of this VM rethrows its original guest value; anything
            // else becomes a guest Error. If building that Error runs out of memory, the
            // out-of-memory exception is thrown instead.
            return _vm.ThrowHostException(ex);
        }
        finally
        {
            foreach (var arg in args)
            {
                arg?.Dispose();
            }
        }
    }
}
