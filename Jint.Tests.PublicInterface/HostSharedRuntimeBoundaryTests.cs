#nullable enable
#pragma warning disable xUnit1031
using Jint.Native;
using Jint.Runtime;

namespace Jint.Tests.PublicInterface;

public sealed partial class HostSharedRuntimeTests
{
    [Fact]
    public void CalleeAndEarlierArgumentEffectsOccurOnceAcrossInterleavedRuns()
    {
        using var host = new Fixture();
        var pair = host.Engine.Evaluate("""
            (() => {
                const effects = [];
                function callee(key) { effects.push('callee:' + key); return (x,y) => x + y; }
                function argument(key) { effects.push('arg:' + key); return key + ':'; }
                return {run: key => callee(key)(argument(key), wait(key)), read: () => effects.join(',')};
            })()
            """).AsObject();
        var entry = pair.Get("run");
        var a = host.Start(entry, JsValue.Undefined, ["a"]);
        var b = host.Start(entry, JsValue.Undefined, ["b"]);
        host.Answer("b", 2);
        host.PumpUntil(() => b.IsCompleted);
        host.Answer("a", 1);
        host.PumpUntil(() => a.IsCompleted);
        Assert.Equal("a:1", a.GetAwaiter().GetResult());
        Assert.Equal("b:2", b.GetAwaiter().GetResult());
        Assert.Equal("callee:a,arg:a,callee:b,arg:b", host.Engine.Invoke(pair.Get("read")).AsString());
    }

    [Fact]
    public void SharedNumericCompoundAssignmentKeepsTheValueReadBeforeSuspension()
    {
        using var host = new Fixture();
        var pair = host.Engine.Evaluate("""
            (() => {
                let shared = 10;
                return {run: key => shared += wait(key), read: () => shared};
            })()
            """).AsObject();
        var entry = pair.Get("run");
        var a = host.Start(entry, JsValue.Undefined, ["a"]);
        var b = host.Start(entry, JsValue.Undefined, ["b"]);
        host.Answer("b", 2);
        host.PumpUntil(() => b.IsCompleted);
        host.Answer("a", 1);
        host.PumpUntil(() => a.IsCompleted);
        Assert.Equal("12", b.GetAwaiter().GetResult());
        Assert.Equal("11", a.GetAwaiter().GetResult());
        Assert.Equal(11, host.Engine.Invoke(pair.Get("read")).AsNumber());
    }

    [Fact]
    public void CompletedOperationsWaitForLaterTurnsInMultipleFunctionRuns()
    {
        using var host = new Fixture();
        var operations = 0;
        var conversions = 0;
        host.Engine.SetValue("immediate", host.Engine.Advanced.CreateHostContinuationFunction("immediate",
            (_, args, _) => { operations++; return new((object?) (int) args[0].AsNumber()); },
            resultConverter: (_, value) => { conversions++; return (int) value!; }));
        var entry = host.Engine.Evaluate("(x => immediate(x) + 10)");
        var a = host.Start(entry, JsValue.Undefined, [1]);
        var b = host.Start(entry, JsValue.Undefined, [2]);
        Assert.Equal(2, operations);
        Assert.Equal(0, conversions);
        Assert.False(a.IsCompleted);
        Assert.False(b.IsCompleted);
        host.PumpUntil(() => a.IsCompleted && b.IsCompleted);
        Assert.Equal("11", a.GetAwaiter().GetResult());
        Assert.Equal("12", b.GetAwaiter().GetResult());
        Assert.Equal(2, conversions);
    }

    [Fact]
    public void SuspendedFunctionRunsPermitDataConstructionButRejectOrdinaryEngineEntry()
    {
        using var host = new Fixture();
        var entry = host.Engine.Evaluate("(ctx => wait(ctx.key))");
        var first = new JsObject(host.Engine);
        first.Set("key", "a");
        var a = host.Start(entry, JsValue.Undefined, [first]);
        var second = new JsObject(host.Engine);
        second.Set("key", "b");
        var b = host.Start(entry, JsValue.Undefined, [second]);
        Assert.Throws<InvalidOperationException>(() => host.Engine.Evaluate("1"));
        Assert.Throws<InvalidOperationException>(() => host.Engine.Invoke(entry, first));
        Assert.Throws<InvalidOperationException>(() => host.Engine.GetValue("wait"));
        Assert.Throws<InvalidOperationException>(() => host.Engine.SetValue("newGlobal", 1));
        Assert.Throws<InvalidOperationException>(() => host.Engine.Modules.Add("new", "export const x=1;"));
        Assert.Throws<InvalidOperationException>(() => host.Engine.Modules.Import("new"));
        Assert.Null(host.Engine.HostContinuationFailure);
        host.Answer("b", 2);
        host.Answer("a", 1);
        host.PumpUntil(() => a.IsCompleted && b.IsCompleted);
        Assert.Equal("1", a.GetAwaiter().GetResult());
        Assert.Equal("2", b.GetAwaiter().GetResult());
    }

}
