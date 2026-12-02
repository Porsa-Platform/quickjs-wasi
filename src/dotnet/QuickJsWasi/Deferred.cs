namespace QuickJsWasi;

public sealed class Deferred
{
    private readonly QuickJs _vm;
    private readonly JSValueHandle _resolve;
    private readonly JSValueHandle _reject;
    private Task? _settled;
    private int _completed;

    internal Deferred(QuickJs vm, JSValueHandle handle, JSValueHandle resolve, JSValueHandle reject)
    {
        _vm = vm;
        Handle = handle;
        _resolve = resolve;
        _reject = reject;
    }

    public JSValueHandle Handle { get; }

    /// <summary>The private resolver pair (for tests).</summary>
    internal JSValueHandle ResolveFunction => _resolve;

    internal JSValueHandle RejectFunction => _reject;

    /// <summary>
    /// A task that completes when the QuickJS promise settles (fulfilled or rejected),
    /// which can be later than the <see cref="Resolve"/>/<see cref="Reject"/> call, e.g.
    /// when resolving with a pending promise or thenable. The subscription is attached on
    /// first access without running guest code, and its callback runs as a guest job, so
    /// call <see cref="QuickJs.ExecutePendingJobs"/> to let it complete. Read this while
    /// <see cref="Handle"/> is still alive.
    ///
    /// <para>
    /// The task faults with <see cref="ObjectDisposedException"/> if the VM is disposed first.
    /// If subscribing fails, the getter throws and the next read tries again.
    /// </para>
    /// </summary>
    /// <exception cref="ObjectDisposedException">The VM was disposed before the first read.</exception>
    public Task Settled
    {
        get
        {
            if (_settled is null)
            {
                if (_vm.IsDisposed) throw new ObjectDisposedException(nameof(QuickJs));
                var name = $"__settle:{_vm.NextInternalId()}";
                var observer = _vm.ObservePromise<bool>(() => _vm.UnregisterInternalCallback(name));
                try
                {
                    using var onSettle = _vm.NewInternalFunction(name, (_, _) =>
                    {
                        observer.Complete(true);
                        return _vm.UndefinedValue;
                    });
                    _vm.PromiseThenRaw(Handle, onSettle, onSettle).Dispose();
                }
                catch
                {
                    // Cache only a successful subscription.
                    observer.Abandon();
                    throw;
                }

                _settled = observer.Task;
            }

            return _settled;
        }
    }

    /// <summary>
    /// Resolve the promise. Only the first <see cref="Resolve"/> or <see cref="Reject"/>
    /// call settles it; later calls are no-ops.
    /// </summary>
    /// <exception cref="JSException">The resolver threw (e.g. out of memory). The pair is still released.</exception>
    public void Resolve(JSValueHandle value) => Settle(_resolve, value);

    /// <summary>
    /// Reject the promise. Only the first <see cref="Resolve"/> or <see cref="Reject"/>
    /// call settles it; later calls are no-ops.
    /// </summary>
    /// <exception cref="JSException">The resolver threw (e.g. out of memory). The pair is still released.</exception>
    public void Reject(JSValueHandle value) => Settle(_reject, value);

    private void Settle(JSValueHandle resolver, JSValueHandle value)
    {
        // Mark as settled before calling the resolver: resolving with an object
        // synchronously reads its `then` property, which can re-enter host code
        // that calls Resolve()/Reject() again. Those nested calls must be no-ops
        // so they don't free the resolver that is still executing.
        if (Interlocked.Exchange(ref _completed, 1) != 0)
        {
            return;
        }

        try
        {
            // A throwing resolver surfaces as a JSException instead of leaving its
            // exception pending on the context.
            _vm.CallFunction(resolver, _vm.UndefinedValue, value).Dispose();
        }
        finally
        {
            // Both functions retain the promise, including its eventual value, so release
            // both once either has been called, even if the call failed: settlement is
            // one-shot, so the pair is never retried.
            _resolve.Dispose();
            _reject.Dispose();
        }
    }
}
