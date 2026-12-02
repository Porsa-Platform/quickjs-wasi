using System.Numerics;
using Xunit;

namespace QuickJsWasi.Tests;

/// <summary>
/// Port of upstream #69 (<c>test/values.test.ts</c>, <c>test/introspection.test.ts</c>):
/// <see cref="QuickJs.NewBigInt"/> and <see cref="JSValueHandle.ToBigInteger"/> are exact for
/// any size, and <see cref="JSValueHandle.Identity"/> is 0 for doubles.
/// </summary>
public sealed class BigIntTests : TestBase
{
    private static readonly BigInteger Two = 2;

    public static TheoryData<string> WideValues => new()
    {
        "0", "1", "-1", "127", "128", "-128", "-129", "255", "256",
        (BigInteger.Pow(Two, 31)).ToString(), (-BigInteger.Pow(Two, 31)).ToString(),
        (BigInteger.Pow(Two, 32)).ToString(), (-BigInteger.Pow(Two, 32)).ToString(),
        (BigInteger.Pow(Two, 63) - 1).ToString(), (-BigInteger.Pow(Two, 63)).ToString(),
        (BigInteger.Pow(Two, 63)).ToString(), (-BigInteger.Pow(Two, 63) - 1).ToString(),
        (BigInteger.Pow(Two, 64) - 1).ToString(), (BigInteger.Pow(Two, 64)).ToString(), (-BigInteger.Pow(Two, 64)).ToString(),
        (BigInteger.Pow(Two, 70)).ToString(), (-BigInteger.Pow(Two, 70)).ToString(), (BigInteger.Pow(Two, 70) + 12345).ToString(),
        (BigInteger.Pow(Two, 1000) - 1).ToString(), (-BigInteger.Pow(Two, 1000) + 7).ToString(),
        (-BigInteger.Pow(Two, 127)).ToString(), (BigInteger.Pow(Two, 127)).ToString(), (BigInteger.Pow(Two, 128) - 1).ToString(),
    };

    [Theory]
    [MemberData(nameof(WideValues))]
    public async Task RoundTripsBigIntsOfAnySizeExactly(string text)
    {
        if (!HasWasm) return;
        var value = BigInteger.Parse(text);
        using var vm = await CreateVmAsync();
        using var toStr = vm.Eval("(x) => String(x)");
        using var handle = vm.NewBigInt(value);
        Assert.Equal("bigint", vm.TypeOf(handle));
        Assert.Equal(value, handle.ToBigInteger());
        using var str = vm.CallFunction(toStr, vm.UndefinedValue, handle);
        Assert.Equal(text, str.ToManagedString());
    }

    [Theory]
    [MemberData(nameof(WideValues))]
    public async Task ReadsGuestBigIntsExactly(string text)
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        using var handle = vm.Eval($"{text}n");
        Assert.Equal(BigInteger.Parse(text), handle.ToBigInteger());
    }

    [Fact]
    public async Task DumpAndHostToHandleKeepWideValuesExact()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        using var wide = vm.Eval("2n ** 70n");
        Assert.Equal(BigInteger.Pow(Two, 70), Assert.IsType<BigInteger>(vm.Dump(wide)));
        using var small = vm.Eval("42n");
        Assert.Equal(42L, Assert.IsType<long>(vm.Dump(small)));

        using var converted = vm.HostToHandle(-BigInteger.Pow(Two, 100));
        using var check = vm.Eval("(x) => x === -(2n ** 100n)");
        using var same = vm.CallFunction(check, vm.UndefinedValue, converted);
        Assert.True(same.ToBoolean());
    }

    [Fact]
    public async Task CreatesWideBigIntsWithoutEvalOrAPristineBigInt()
    {
        if (!HasWasm) return;
        byte[] toStrBytecode;
        using (var full = await CreateVmAsync())
        {
            toStrBytecode = full.Compile("(x) => String(x)");
        }

        using var vm = await CreateVmAsync(o => o.Intrinsics = Intrinsics.ALL & ~Intrinsics.EVAL);
        Assert.Throws<JSException>(() => { vm.Eval("1").Dispose(); }).Dispose();
        using var fakeBigInt = vm.NewHostFunction("BigInt", (_, _) => vm.NewBigInt64(0));
        vm.Global.SetProp("BigInt", fakeBigInt);

        foreach (var value in new[] { BigInteger.Pow(Two, 70), -BigInteger.Pow(Two, 70), BigInteger.Pow(Two, 1000) - 1 })
        {
            using var handle = vm.NewBigInt(value);
            Assert.Equal(value, handle.ToBigInteger());
            using var toStr = vm.EvalBytecode(toStrBytecode);
            using var str = vm.CallFunction(toStr, vm.UndefinedValue, handle);
            Assert.Equal(value.ToString(), str.ToManagedString());
        }
    }

    [Fact]
    public async Task ThrowsRangeErrorBeyondTheEngineLimit()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        var error = Assert.Throws<JSException>(() => vm.NewBigInt(BigInteger.One << 2_000_000));
        error.Dispose();
        Assert.Contains("too large", error.Message);
        using var handle = vm.NewBigInt(BigInteger.Pow(Two, 70));
        Assert.Equal(BigInteger.Pow(Two, 70), handle.ToBigInteger());
    }

    [Fact]
    public async Task IdentityIsZeroForDoubles()
    {
        if (!HasWasm) return;
        using var vm = await CreateVmAsync();
        foreach (var expression in new[]
                 {
                     "0.1", "0.2", "8104.4", "30925.6", "2**31", "2**53", "-1.5", "-0", "1e-300", "1e300", "-1e300",
                     "Number.MIN_VALUE", "Number.MAX_VALUE", "Infinity", "-Infinity", "NaN",
                 })
        {
            using var handle = vm.Eval(expression);
            Assert.True(handle.IsNumber, expression);
            Assert.True(handle.Identity == 0, expression);
        }

        foreach (var value in new[] { 0.1, 0.2, 8104.4, 30925.6, Math.Pow(2, 31), -1.5, 1e300 })
        {
            using var handle = vm.NewNumber(value);
            Assert.True(handle.Identity == 0, value.ToString());
        }
    }
}
