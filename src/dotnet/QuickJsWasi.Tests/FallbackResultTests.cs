using Xunit;

namespace QuickJsWasi.Tests;

/// <summary>
/// Port of "existing fallback results remain compatible with construction" from upstream
/// <c>test/function-construction-failures.test.ts</c>: the fallbacks that read a failure as an
/// empty result keep their pending error, and creating a host function afterwards still works
/// (successful construction preserves that earlier exception).
/// </summary>
public sealed class FallbackResultTests : TestBase
{
    private static void AssertNextFunctionWorks(QuickJs vm)
    {
        using var fn = vm.NewHostFunction("after", (_, _) => vm.TrueValue);
        using var result = vm.CallFunction(fn, vm.UndefinedValue);
        Assert.True(result.ToBoolean());
    }

    private static string? PendingMessage(QuickJs vm)
    {
        using var pending = vm.GetException();
        if (vm.Exports.TypeOf(pending.Ptr) == 4) return null; // no pending exception
        using var message = pending.GetProp("message");
        return message.ToManagedString();
    }

    [Fact]
    public async Task DumpResultsAreUnchanged()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        using (var obj = vm.Eval("({ a: 1 })"))
            Assert.Equal(new Dictionary<string, object?> { ["a"] = 1d }, vm.Dump(obj));
        using (var array = vm.Eval("[1, 2]"))
            Assert.Equal(new object?[] { 1d, 2d }, vm.Dump(array));
        using (var error = vm.Eval("new Error('guest')"))
        {
            var dumped = Assert.IsType<Exception>(vm.Dump(error));
            Assert.Equal("guest", dumped.Message);
            Assert.Equal("Error", dumped.Source);
        }

        using (var typed = vm.Eval("new Uint8Array([1, 2])"))
            Assert.Equal(new byte[] { 1, 2 }, vm.Dump(typed));
        using (var proxy = vm.Eval("new Proxy({}, { ownKeys() { throw new Error('keys failed'); } })"))
            Assert.Equal(new Dictionary<string, object?>(), vm.Dump(proxy));

        Assert.Equal("keys failed", PendingMessage(vm));
        AssertNextFunctionWorks(vm);
    }

    [Theory]
    [InlineData("ordinary object", "({})")]
    [InlineData("detached view", "(() => { const b = new ArrayBuffer(8), v = new Uint8Array(b); b.transfer(); return v; })()")]
    public async Task ByteArrayConversionErrorsPermitTheNextFunction(string kind, string source)
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        using var value = vm.Eval(source);
        Assert.Throws<InvalidOperationException>(() => value.ToByteArray());
        Assert.NotNull(kind);
        AssertNextFunctionWorks(vm);
    }

    [Fact]
    public async Task DetachedBufferConversionPermitsTheNextFunction()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        using var value = vm.Eval("(() => { const b = new ArrayBuffer(8); b.transfer(); return b; })()");
        // .NET reads a detached ArrayBuffer as empty (its byte length is 0); TS throws.
        Assert.Empty(value.ToByteArray());
        AssertNextFunctionWorks(vm);
    }

    public static TheoryData<string> Methods => new()
    {
        "Keys", "GetOwnPropertyNames", "GetOwnPropertyKeys", "ToManagedString", "HasOwnProperty", "PropertyIsEnumerable",
    };

    [Theory]
    [MemberData(nameof(Methods))]
    public async Task EnumerationFallbacksKeepTheirPendingError(string method)
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        using var value = vm.Eval("""
            new Proxy({}, {
              ownKeys() { throw new Error("keys failed"); },
              getOwnPropertyDescriptor() { throw new Error("descriptor failed"); },
              get() { return () => { throw new Error("coercion failed"); }; }
            })
            """);
        object result = method switch
        {
            "Keys" => value.Keys(),
            "GetOwnPropertyNames" => value.GetOwnPropertyNames(),
            "GetOwnPropertyKeys" => value.GetOwnPropertyKeys().ToArray(),
            "ToManagedString" => value.ToManagedString(),
            "HasOwnProperty" => value.HasOwnProperty("x"),
            _ => value.PropertyIsEnumerable("x"),
        };

        switch (method)
        {
            case "ToManagedString":
                Assert.Equal(string.Empty, result); // TS reads "<null>"
                break;
            case "HasOwnProperty" or "PropertyIsEnumerable":
                Assert.Equal(false, result);
                break;
            default:
                Assert.Empty(((System.Collections.IEnumerable)result).Cast<object>());
                break;
        }

        var expected = method switch
        {
            "ToManagedString" => "coercion failed",
            "HasOwnProperty" or "PropertyIsEnumerable" => "descriptor failed",
            _ => "keys failed",
        };
        Assert.Equal(expected, PendingMessage(vm));
        AssertNextFunctionWorks(vm);
    }
}
