#nullable enable
#pragma warning disable xUnit1031
using Jint.Native;
using Jint.Runtime.Continuations;

namespace Jint.Tests.Runtime;

public sealed partial class HostSharedRuntimeIntegrityTests
{
    [Theory]
    [InlineData("local")]
    [InlineData("global")]
    [InlineData("continuation")]
    public void PureVariableStringAppendHasLinearAllocationGrowth(string mode)
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var function = engine.Evaluate("(function(n, part) {let s=''; for(let i=0;i<n;i++) s+=part; return s.length;})");
        var script = Engine.PrepareScript("var s=''; var part='x'; for(var i=0;i<n;i++) s+=part; s.length;");
        long Measure(int length)
        {
            engine.SetValue("n", length);
            var before = GC.GetAllocatedBytesForCurrentThread();
            var result = mode switch
            {
                "global" => engine.Evaluate(script).AsNumber(),
                "continuation" => engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [length, "x"], scheduler,
                    static (_, value) => value.AsNumber()).GetAwaiter().GetResult(),
                _ => engine.Invoke(function, length, "x").AsNumber()
            };
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(length, result);
            return allocated;
        }
        Measure(100);
        Measure(100);
        var small = Measure(2000);
        var large = Measure(8000);
        // Four times the text permits six times the allocations plus fixed runtime noise,
        // but rejects the ~16x growth of repeatedly cloning the whole prefix. No timing gate.
        Assert.True(large <= small * 6 + 65_536, $"Allocation growth was nonlinear: {small} -> {large}");
    }

    [Fact]
    public void FatalDiagnosticRetainsTheOriginWhileIdentifyingAffectedTasksSeparately()
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var pending = new TaskCompletionSource<object?>();
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait", (_, _, _) => new(pending.Task)));
        var entry = engine.Evaluate("(() => wait())");
        var a = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], scheduler);
        var origin = Assert.Single(engine.HostContinuationRuns);
        var b = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], scheduler);
        origin.ScheduleResume();
        DedicatedThread.Run(scheduler.RunOne);
        Assert.Throws<InvalidOperationException>(() => a.GetAwaiter().GetResult());
        Assert.Throws<InvalidOperationException>(() => b.GetAwaiter().GetResult());
        var aIdentity = engine.GetHostContinuationIdentity(a)!;
        var bIdentity = engine.GetHostContinuationIdentity(b)!;
        Assert.NotSame(aIdentity, bIdentity);
        Assert.Same(aIdentity, aIdentity.LastDiagnostic!.Identity);
        Assert.Same(aIdentity.LastDiagnostic, bIdentity.LastDiagnostic);
        Assert.Same(aIdentity, bIdentity.LastDiagnostic!.Identity);
        Assert.Equal(HostContinuationFailurePhase.Scheduler, bIdentity.LastDiagnostic.Phase);
    }
}
