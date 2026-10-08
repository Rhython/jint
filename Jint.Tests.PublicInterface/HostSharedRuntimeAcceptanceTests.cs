#nullable enable
#pragma warning disable xUnit1031
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Continuations;

namespace Jint.Tests.PublicInterface;

public sealed partial class HostSharedRuntimeTests
{
    [Fact]
    public void HostFunctionConstructionUsesTheSameGateAsItsFactory()
    {
        using var host = new Fixture();
        var entry = host.Engine.Evaluate("(() => wait('pending'))");
        var task = host.Start(entry, JsValue.Undefined, []);
        Assert.Throws<InvalidOperationException>(() => host.Engine.Advanced.CreateHostContinuationFunction("new", (_, _, _) => new(1)));
        Assert.Throws<InvalidOperationException>(() => new HostContinuationFunction(host.Engine, "new", (_, _, _) => new(1)));
        host.Answer("pending", 1);
        host.PumpUntil(() => task.IsCompleted);
        Assert.Equal("1", task.GetAwaiter().GetResult());
    }

    [Fact]
    public void TaskIdentityKeepsEachRunsDiagnosticAfterAnotherRunFails()
    {
        using var host = new Fixture();
        var entry = host.Engine.Evaluate("(key => {wait(key); if(key === 'a') throw new Error(key); return key;})");
        var a = host.Start(entry, JsValue.Undefined, ["a"]);
        var b = host.Engine.InvokeWithHostContinuationsAsync<string>(entry, JsValue.Undefined, ["b"], host,
            static (_, _) => throw new InvalidOperationException("conversion"));
        var aIdentity = host.Engine.GetHostContinuationIdentity(a);
        var bIdentity = host.Engine.GetHostContinuationIdentity(b);
        Assert.NotNull(aIdentity);
        Assert.NotNull(bIdentity);
        Assert.NotSame(aIdentity, bIdentity);
        host.Answer("a", 1);
        host.PumpUntil(() => a.IsCompleted);
        Assert.Throws<JavaScriptException>(() => a.GetAwaiter().GetResult());
        host.Answer("b", 2);
        host.PumpUntil(() => b.IsCompleted);
        Assert.Throws<InvalidOperationException>(() => b.GetAwaiter().GetResult());
        Assert.Same(aIdentity, aIdentity.LastDiagnostic!.Identity);
        Assert.Same(bIdentity, bIdentity.LastDiagnostic!.Identity);
        Assert.Equal(HostContinuationFailurePhase.Execution, aIdentity.LastDiagnostic.Phase);
        Assert.Equal(HostContinuationFailurePhase.CompletionConversion, bIdentity.LastDiagnostic.Phase);
        Assert.NotSame(aIdentity.LastDiagnostic, host.Engine.LastHostContinuationDiagnostic);
        Assert.Null(host.Engine.GetHostContinuationIdentity(Task.CompletedTask));
    }
}
