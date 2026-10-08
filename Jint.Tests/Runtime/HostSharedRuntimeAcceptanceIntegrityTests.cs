#nullable enable
#pragma warning disable xUnit1031
using System.Runtime.CompilerServices;
using Jint.Native;
using Jint.Native.Function;
using Jint.Runtime;
using Jint.Runtime.Continuations;
using Jint.Runtime.Environments;
using Jint.Runtime.Interop;
using Jint.Runtime.Modules;

namespace Jint.Tests.Runtime;

public sealed partial class HostSharedRuntimeIntegrityTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SchedulerFailureAtSliceEntryIsAttributedWithoutDisablingOtherRuns(bool resume, bool throws)
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        using var otherScheduler = new Scheduler();
        var pending = new TaskCompletionSource<object?>();
        var otherPending = new TaskCompletionSource<object?>();
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait",
            (_, args, _) => new(args[0].AsBoolean() ? pending.Task : otherPending.Task)));
        var entry = engine.Evaluate("(first => wait(first))");
        var b = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [false], otherScheduler);
        scheduler.ThrowOnSelectedCheck = throws;
        if (!resume) scheduler.RejectOnCheckAccessCall = 2;
        var a = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [true], scheduler);
        if (resume)
        {
            scheduler.RejectOnCheckAccessCall = scheduler.CheckAccessCount + 2;
            pending.SetResult(1);
            scheduler.PumpUntil(() => a.IsCompleted);
        }
        Assert.Throws<InvalidOperationException>(() => a.GetAwaiter().GetResult());
        var diagnostic = engine.GetHostContinuationIdentity(a)!.LastDiagnostic!;
        Assert.Equal(HostContinuationFailurePhase.Scheduler, diagnostic.Phase);
        Assert.False(diagnostic.DisablesEngine);
        Assert.Null(engine.HostContinuationFailure);
        Assert.False(b.IsCompleted);
        otherPending.SetResult(2);
        otherScheduler.PumpUntil(() => b.IsCompleted);
        Assert.Equal(2, b.GetAwaiter().GetResult().AsNumber());
        Assert.Empty(engine.HostContinuationRuns);
    }

    [Fact]
    public void RecursionLimitsCountEachLogicalRunRatherThanSuspendedSiblings()
    {
        using var engine = new Engine(options => options.LimitRecursion(8));
        using var scheduler = new Scheduler();
        var answers = new Dictionary<string, TaskCompletionSource<object?>>();
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait", (_, args, _) =>
        {
            var pending = new TaskCompletionSource<object?>();
            answers.Add(args[0].AsString(), pending);
            return new(pending.Task);
        }));
        var entry = engine.Evaluate("(function recurse(key, depth) { return depth ? recurse(key, depth - 1) + 1 : wait(key); })");
        var a = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, ["a", 5], scheduler);
        var b = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, ["b", 5], scheduler);
        Assert.Equal(2, answers.Count);
        Assert.Equal(0, engine.CallStack.Count);
        var overflow = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, ["overflow", 12], scheduler);
        Assert.Throws<RecursionDepthOverflowException>(() => overflow.GetAwaiter().GetResult());
        Assert.False(answers.ContainsKey("overflow"));
        answers["b"].SetResult(20);
        scheduler.PumpUntil(() => b.IsCompleted);
        answers["a"].SetResult(10);
        scheduler.PumpUntil(() => a.IsCompleted);
        Assert.Equal(15, a.GetAwaiter().GetResult().AsNumber());
        Assert.Equal(25, b.GetAwaiter().GetResult().AsNumber());
        Assert.Null(engine.HostContinuationFailure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellationRaceCleansOnceWhileAnotherRunCompletes(bool cancelBeforeConsumption)
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        using var cancel = new CancellationTokenSource();
        var pending = new TaskCompletionSource<object?>();
        var conversions = 0;
        var cleanups = new int[2];
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait", (_, _, _) => new(pending.Task),
            resultConverter: (_, _) => { conversions++; return 1; }));
        var entry = engine.Evaluate("(() => wait())");
        var a = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], scheduler, cancel.Token);
        var runA = Assert.Single(engine.HostContinuationRuns);
        var b = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], scheduler);
        var runB = engine.HostContinuationRuns.Single(run => !ReferenceEquals(run, runA));
        runA.Root.Data.GetOrCreate<CallbackCleanup>(new object()).Callback = () => cleanups[0]++;
        runB.Root.Data.GetOrCreate<CallbackCleanup>(new object()).Callback = () => cleanups[1]++;
        pending.SetResult(1);
        scheduler.WaitForPost();
        if (cancelBeforeConsumption) cancel.Cancel();
        scheduler.PumpUntil(() => a.IsCompleted && b.IsCompleted);
        if (cancelBeforeConsumption) Assert.ThrowsAny<OperationCanceledException>(() => a.GetAwaiter().GetResult());
        else
        {
            cancel.Cancel();
            Assert.Equal(1, a.GetAwaiter().GetResult().AsNumber());
        }
        Assert.Equal(1, b.GetAwaiter().GetResult().AsNumber());
        Assert.Equal(cancelBeforeConsumption ? 1 : 2, conversions);
        Assert.Equal(new[] {1, 1}, cleanups);
        Assert.Empty(engine.HostContinuationRuns);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void OwnerIdlePostFailureOnlyEndsItsRun(bool cancel, bool inline)
    {
        DedicatedThread.Run(() =>
        {
            using var engine = new Engine();
            using var scheduler = new Scheduler();
            using var cancellation = new CancellationTokenSource();
            var first = new TaskCompletionSource<object?>();
            var second = new TaskCompletionSource<object?>();
            engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait",
                (_, args, _) => new(args[0].AsBoolean() ? first.Task : second.Task)));
            var entry = engine.Evaluate("(first => wait(first))");
            var a = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [true], scheduler, cancellation.Token);
            var b = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [false], scheduler);
            scheduler.Inline = inline;
            scheduler.ThrowOnPost = !inline;
            if (cancel) cancellation.Cancel();
            else first.SetResult(1);
            Assert.Throws<InvalidOperationException>(() => a.GetAwaiter().GetResult());
            Assert.False(b.IsCompleted);
            Assert.Null(engine.HostContinuationFailure);
            Assert.Equal(HostContinuationFailurePhase.Scheduler, engine.GetHostContinuationIdentity(a)!.LastDiagnostic!.Phase);
            scheduler.Inline = false;
            scheduler.ThrowOnPost = false;
            second.SetResult(2);
            scheduler.PumpUntil(() => b.IsCompleted);
            Assert.Equal(2, b.GetAwaiter().GetResult().AsNumber());
            Assert.Empty(engine.HostContinuationRuns);
        });
    }

    [Fact]
    public void DisposeClearsLoopAndIntermediateExpressionFramesWithoutJsFinally()
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var pending = new TaskCompletionSource<object?>();
        var finalizers = 0;
        var conversions = 0;
        engine.SetValue("mark", new Action(() => finalizers++));
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait", (_, _, _) => new(pending.Task),
            resultConverter: (_, _) => { conversions++; return 1; }));
        var loop = engine.Evaluate("(() => {try {for(let i=0;i<3;i++) wait();} finally {mark();}})");
        var expression = engine.Evaluate("(() => {try {return 1 + [2, wait()][1];} finally {mark();}})");
        var a = engine.InvokeWithHostContinuationsAsync(loop, JsValue.Undefined, [], scheduler);
        var b = engine.InvokeWithHostContinuationsAsync(expression, JsValue.Undefined, [], scheduler);
        engine.Dispose();
        Assert.Throws<ObjectDisposedException>(() => a.GetAwaiter().GetResult());
        Assert.Throws<ObjectDisposedException>(() => b.GetAwaiter().GetResult());
        pending.SetResult(1);
        Assert.Equal(0, finalizers);
        Assert.Equal(0, conversions);
        Assert.Empty(engine.HostContinuationRuns);
        Assert.Equal(0, engine.CallStack.Count);
    }

    [Fact]
    public void DisabledGenerationCannotResumeItsOperationsInAReplacementEngine()
    {
        using var old = new Engine();
        using var oldScheduler = new Scheduler();
        var oldPending = new TaskCompletionSource<object?>();
        var oldConversions = 0;
        old.SetValue("wait", old.Advanced.CreateHostContinuationFunction("wait", (_, _, _) => new(oldPending.Task),
            resultConverter: (_, _) => { oldConversions++; return 1; }));
        var oldEntry = old.Evaluate("(() => wait())");
        var oldTask = old.InvokeWithHostContinuationsAsync(oldEntry, JsValue.Undefined, [], oldScheduler);
        var oldRun = Assert.Single(old.HostContinuationRuns);
        // Deliver a queued callback from a wrong thread; the unfinished operation is left alive.
        oldRun.ScheduleResume();
        DedicatedThread.Run(oldScheduler.RunOne);
        Assert.NotNull(old.HostContinuationFailure);
        old.Dispose();
        Assert.Throws<InvalidOperationException>(() => oldTask.GetAwaiter().GetResult());

        using var replacement = new Engine();
        using var scheduler = new Scheduler();
        var pending = new TaskCompletionSource<object?>();
        var conversions = 0;
        replacement.SetValue("wait", replacement.Advanced.CreateHostContinuationFunction("wait", (_, _, _) => new(pending.Task),
            resultConverter: (_, value) => { conversions++; return (int) value!; }));
        var entry = replacement.Evaluate("(() => wait() + 10)");
        var task = replacement.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], scheduler);
        Assert.NotEqual(old.GetHostContinuationIdentity(oldTask)!.EngineGeneration,
            replacement.GetHostContinuationIdentity(task)!.EngineGeneration);
        oldPending.SetResult(100);
        Assert.False(task.IsCompleted);
        Assert.Equal(0, oldConversions);
        Assert.Equal(0, conversions);
        pending.SetResult(2);
        scheduler.PumpUntil(() => task.IsCompleted);
        Assert.Equal(12, task.GetAwaiter().GetResult().AsNumber());
        Assert.Equal(1, conversions);
        Assert.Null(replacement.HostContinuationFailure);
        Assert.True(old.GetHostContinuationIdentity(oldTask)!.LastDiagnostic!.DisablesEngine);
    }

    [Fact]
    public void EndSliceFailureDisablesAllRunsAndDisposeDoesNotExecuteJs()
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var pending = new TaskCompletionSource<object?>();
        var finalizers = 0;
        engine.SetValue("mark", new Action(() => finalizers++));
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait", (_, _, _) => new(pending.Task),
            resultConverter: (_, _) => { engine.ActiveHostContinuationRun!.EndSlice(); return 1; }));
        var entry = engine.Evaluate("(() => { try { wait(); } finally { mark(); } })");
        var a = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], scheduler);
        var b = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], scheduler);
        pending.SetResult(1);
        scheduler.PumpUntil(() => a.IsCompleted && b.IsCompleted);
        Assert.ThrowsAny<Exception>(() => a.GetAwaiter().GetResult());
        Assert.ThrowsAny<Exception>(() => b.GetAwaiter().GetResult());
        Assert.NotNull(engine.HostContinuationFailure);
        var before = finalizers;
        engine.Dispose();
        Assert.Equal(before, finalizers);
        Assert.Empty(engine.HostContinuationRuns);
    }

    [Fact]
    public void FailureDeferredDuringOwnerCleanupReachesTerminalStateWithoutAnotherSlice()
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        using var cancelA = new CancellationTokenSource();
        using var cancelB = new CancellationTokenSource();
        var pending = new TaskCompletionSource<object?>();
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait", (_, _, _) => new(pending.Task)));
        var entry = engine.Evaluate("(() => wait())");
        var a = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], scheduler, cancelA.Token);
        var runA = Assert.Single(engine.HostContinuationRuns);
        var b = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], scheduler, cancelB.Token);
        var runB = engine.HostContinuationRuns.Single(run => !ReferenceEquals(run, runA));
        var cleanups = new int[2];
        runA.Root.Data.GetOrCreate<CallbackCleanup>(new object()).Callback = () =>
        {
            cleanups[0]++;
            scheduler.ThrowOnPost = true;
            cancelB.Cancel();
            Assert.Same(runA, engine.ActiveHostContinuationRun);
            Assert.False(b.IsCompleted);
            scheduler.ThrowOnPost = false;
        };
        runB.Root.Data.GetOrCreate<CallbackCleanup>(new object()).Callback = () => cleanups[1]++;
        cancelA.Cancel();
        scheduler.PumpUntil(() => a.IsCompleted && b.IsCompleted);
        Assert.ThrowsAny<OperationCanceledException>(() => a.GetAwaiter().GetResult());
        Assert.Throws<InvalidOperationException>(() => b.GetAwaiter().GetResult());
        Assert.Equal(new[] {1, 1}, cleanups);
        Assert.Empty(engine.HostContinuationRuns);
        Assert.Null(engine.HostContinuationFailure);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NativeFailuresAndHostFailuresHaveDifferentOrigins(bool hostSupplied, bool catchClr)
    {
        using var engine = new Engine(options => { if (catchClr) options.CatchClrExceptions(); });
        using var scheduler = new Scheduler();
        static JsValue Fail(JsValue receiver, JsValue[] arguments) => throw new InvalidOperationException("injected failure");
        engine.SetValue("fail", hostSupplied
            ? new ClrFunction(engine, "fail", Fail)
            : new ClrFunction(engine, engine.Realm, "fail", Fail));
        var entry = engine.Evaluate("(() => fail())");
        var task = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], scheduler);
        if (hostSupplied && catchClr) Assert.Throws<JavaScriptException>(() => task.GetAwaiter().GetResult());
        else Assert.Throws<InvalidOperationException>(() => task.GetAwaiter().GetResult());
        var diagnostic = engine.GetHostContinuationIdentity(task)!.LastDiagnostic!;
        Assert.Equal(hostSupplied ? HostContinuationFailurePhase.Operation : HostContinuationFailurePhase.Execution, diagnostic.Phase);
        Assert.Equal(!hostSupplied, diagnostic.DisablesEngine);
        Assert.Equal(!hostSupplied, engine.HostContinuationFailure is not null);
    }

    [Fact]
    public void RegExpNativeMethodErrorsAreExecutionFailures()
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var entry = engine.Evaluate("(() => RegExp.prototype.exec.call({}))");
        var task = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], scheduler);
        Assert.Throws<JavaScriptException>(() => task.GetAwaiter().GetResult());
        Assert.Equal(HostContinuationFailurePhase.Execution, engine.GetHostContinuationIdentity(task)!.LastDiagnostic!.Phase);
        Assert.Null(engine.HostContinuationFailure);
    }

    [Fact]
    public void InitializationReuseEnvironmentNeverHoldsContinuationArguments()
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        engine.Execute("let outer = 7; function helper(ctx) { let local = ctx; return () => outer; }");
        var helper = Assert.IsType<ScriptFunction>(engine.GetValue("helper"));
        var closure = Assert.IsType<ScriptFunction>(engine.Invoke(helper, JsValue.Null));
        var cached = Assert.IsType<FunctionEnvironment>(helper._envReuse);
        Assert.Same(cached, closure._environment);
        var weak = InvokeWithTemporaryContext(engine, scheduler, helper);
        Assert.Same(cached, helper._envReuse);
        Assert.Equal(7, engine.Invoke(closure).AsNumber());
        CollectUntilDead(weak);
        GC.KeepAlive(helper);
        GC.KeepAlive(closure);
    }

    [Theory]
    [InlineData("return globalValue + 1;")]
    [InlineData("globalValue += 1; return 0;")]
    [InlineData("globalValue++; return 0;")]
    public void GlobalDescriptorFastPathsDoNotRetainRunEnvironments(string body)
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        engine.SetValue("globalValue", 1);
        var entry = engine.Evaluate("(function(ctx) { " + body + " })");
        engine.Invoke(entry, JsValue.Null); // Populate the identifier's global descriptor cache.
        var weak = InvokeWithTemporaryContext(engine, scheduler, entry);
        CollectUntilDead(weak);
        GC.KeepAlive(entry);
    }

    [Fact]
    public void SynchronousPrimitiveResultsStillHaveDistinctTaskIdentities()
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var entry = engine.Evaluate("(() => 1)");
        var a = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], scheduler, static (_, value) => value.AsInteger());
        var b = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], scheduler, static (_, value) => value.AsInteger());
        Assert.NotSame(a, b);
        Assert.NotSame(engine.GetHostContinuationIdentity(a), engine.GetHostContinuationIdentity(b));
        Assert.Equal(1, a.GetAwaiter().GetResult());
        Assert.Equal(1, b.GetAwaiter().GetResult());
    }

    [Fact]
    public void DisposeIsAttributedToDisposalWithoutExecutingFinally()
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var finalizers = 0;
        engine.SetValue("mark", new Action(() => finalizers++));
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait", (_, _, _) => new(new TaskCompletionSource<object?>().Task)));
        var entry = engine.Evaluate("(() => { try { wait(); } finally { mark(); } })");
        var a = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], scheduler);
        var b = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], scheduler);
        engine.Dispose();
        Assert.Throws<ObjectDisposedException>(() => a.GetAwaiter().GetResult());
        Assert.Throws<ObjectDisposedException>(() => b.GetAwaiter().GetResult());
        Assert.Equal(0, finalizers);
        Assert.Equal(HostContinuationFailurePhase.Disposal, engine.GetHostContinuationIdentity(a)!.LastDiagnostic!.Phase);
        Assert.Equal(HostContinuationFailurePhase.Disposal, engine.GetHostContinuationIdentity(b)!.LastDiagnostic!.Phase);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference InvokeWithTemporaryContext(Engine engine, Scheduler scheduler, JsValue entry)
    {
        var context = new JsObject(engine);
        var weak = new WeakReference(context);
        // Do not retain an escaping returned closure in the task result; this test concerns the
        // initialization closure and interpreter caches, not a host-held live result.
        var task = engine.InvokeWithHostContinuationsAsync(entry, context, [context], scheduler, static (_, _) => 0);
        Assert.Equal(0, task.GetAwaiter().GetResult());
        return weak;
    }

    private static void CollectUntilDead(WeakReference reference)
    {
        for (var i = 0; i < 3 && reference.IsAlive; i++)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        }
        Assert.False(reference.IsAlive);
    }

    private sealed class CallbackCleanup : SuspendData
    {
        internal Action? Callback;
        internal override void Cleanup(Engine engine) => Callback?.Invoke();
    }
}
