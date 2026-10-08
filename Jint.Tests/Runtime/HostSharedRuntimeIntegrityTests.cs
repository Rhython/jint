#nullable enable
#pragma warning disable xUnit1031
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Jint.Native;
using Jint.Native.Function;
using Jint.Runtime;
using Jint.Runtime.Continuations;
using Jint.Runtime.Environments;
using Environment = System.Environment;

namespace Jint.Tests.Runtime;

public sealed partial class HostSharedRuntimeIntegrityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OffOwnerSchedulingFaultDisablesAllRunsAndOwnerDisposesThem(bool wrongThread)
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var pending = new TaskCompletionSource<object?>();
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait", (_, _, _) => new(pending.Task)));
        var function = engine.Evaluate("(() => wait())");
        var a = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], scheduler);
        var b = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], scheduler);
        Assert.Equal(2, engine.HostContinuationRuns.Count);
        if (wrongThread)
        {
            pending.SetResult(1);
            scheduler.WaitForPost();
            DedicatedThread.Run(scheduler.RunOne);
        }
        else
        {
            scheduler.ThrowOnPost = true;
            DedicatedThread.Run(() => pending.SetResult(1));
        }
        Assert.True(SpinWait.SpinUntil(() => a.IsCompleted && b.IsCompleted, TimeSpan.FromSeconds(10)));
        Assert.NotNull(engine.HostContinuationFailure);
        Assert.Equal(HostContinuationFailurePhase.Scheduler, engine.LastHostContinuationDiagnostic!.Phase);
        Assert.True(engine.LastHostContinuationDiagnostic.DisablesEngine);
        Assert.Throws<InvalidOperationException>(() => { _ = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], scheduler); });
        engine.Dispose();
        Assert.Empty(engine.HostContinuationRuns);
        Assert.ThrowsAny<Exception>(() => a.GetAwaiter().GetResult());
        Assert.ThrowsAny<Exception>(() => b.GetAwaiter().GetResult());
    }

    [Fact]
    public void FailingAnotherRunsInlinePostDoesNotCleanTheExecutingSlice()
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        using var cancellation = new CancellationTokenSource();
        var pending = new TaskCompletionSource<object?>();
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait", (_, _, _) => new(pending.Task)));
        var function = engine.Evaluate("(() => wait())");
        engine.SetValue("cancelOther", new Action(() =>
        {
            var current = engine.ActiveHostContinuationRun;
            var depth = engine.CallStack.Count;
            scheduler.Inline = true;
            cancellation.Cancel();
            Assert.Same(current, engine.ActiveHostContinuationRun);
            Assert.Equal(depth, engine.CallStack.Count);
            Assert.Equal(2, engine.HostContinuationRuns.Count);
            scheduler.Inline = false;
        }));
        var second = engine.Evaluate("(() => { cancelOther(); return 42; })");
        var a = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], scheduler, cancellation.Token);
        var b = engine.InvokeWithHostContinuationsAsync(second, JsValue.Undefined, [], scheduler);
        Assert.Equal(42, b.GetAwaiter().GetResult().AsNumber());
        Assert.Throws<InvalidOperationException>(() => a.GetAwaiter().GetResult());
        Assert.Empty(engine.HostContinuationRuns);
        Assert.Null(engine.HostContinuationFailure);
        Assert.Equal(0, engine.CallStack.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CleanupAndFinalResetFailuresDisableEngine(bool finalReset)
    {
        var constraint = new ResetFailure();
        using var engine = new Engine(options => options.Constraint(constraint));
        using var scheduler = new Scheduler();
        var pending = new TaskCompletionSource<object?>();
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait", (_, _, _) => new(pending.Task),
            resultConverter: (_, _) => { constraint.Armed = finalReset; return 1; }));
        var function = engine.Evaluate("(() => wait())");
        var a = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], scheduler);
        var b = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], scheduler);
        if (!finalReset)
        {
            foreach (var run in engine.HostContinuationRuns)
                run.Root.Data.GetOrCreate<ThrowingCleanup>(new object());
        }
        pending.SetResult(1);
        scheduler.PumpUntil(() => a.IsCompleted && b.IsCompleted);
        Assert.NotNull(engine.HostContinuationFailure);
        Assert.True(engine.LastHostContinuationDiagnostic!.DisablesEngine);
        Assert.ThrowsAny<Exception>(() => a.GetAwaiter().GetResult());
        Assert.ThrowsAny<Exception>(() => b.GetAwaiter().GetResult());
        constraint.Armed = false;
        engine.Dispose();
        Assert.Empty(engine.HostContinuationRuns);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SliceAndExecutionBaselineInvariantFailuresHaveVisibleTerminalStates(bool corruptBaseline)
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var pending = new TaskCompletionSource<object?>();
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait", (_, _, _) => new(pending.Task),
            resultConverter: (_, _) =>
            {
                if (corruptBaseline) engine.EnterExecutionContext(engine.ExecutionContext);
                return 1;
            }));
        var function = engine.Evaluate("(() => wait())");
        var task = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], scheduler);
        var run = Assert.Single(engine.HostContinuationRuns);
        if (!corruptBaseline) Assert.True(run.TryBeginSlice());
        pending.SetResult(1);
        scheduler.PumpUntil(() => task.IsCompleted);
        Assert.Throws<InvalidOperationException>(() => task.GetAwaiter().GetResult());
        Assert.NotNull(engine.HostContinuationFailure);
        Assert.True(engine.LastHostContinuationDiagnostic!.DisablesEngine);
        engine.Dispose();
        Assert.Empty(engine.HostContinuationRuns);
        Assert.Equal(0, engine.CallStack.Count);
        Assert.False(engine.IsEvaluationInProgress);
    }

    [Fact]
    public void OwnerIdentityCannotChangeBetweenRuns()
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var function = engine.Evaluate("(() => 1)");
        Assert.Equal(1, engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], scheduler).GetAwaiter().GetResult().AsNumber());
        DedicatedThread.Run(() =>
        {
            using var other = new Scheduler();
            Assert.Throws<InvalidOperationException>(() => { _ = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], other); });
        });
        Assert.Null(engine.HostContinuationFailure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailingSchedulerAccessCheckStillHasOwnerCleanupAndTerminalTask(bool throws)
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var pending = new TaskCompletionSource<object?>();
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait", (_, _, _) => new(pending.Task)));
        var function = engine.Evaluate("(() => wait())");
        var task = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], scheduler);
        scheduler.ThrowOnCheckAccess = throws;
        scheduler.RejectCheckAccess = !throws;
        pending.SetResult(1);
        scheduler.PumpUntil(() => task.IsCompleted);
        Assert.Throws<InvalidOperationException>(() => task.GetAwaiter().GetResult());
        Assert.Empty(engine.HostContinuationRuns);
        Assert.Equal(HostContinuationFailurePhase.Scheduler, engine.LastHostContinuationDiagnostic!.Phase);
        engine.Dispose();
    }

    [Theory]
    [InlineData("statement")]
    [InlineData("time")]
    [InlineData("allocation")]
    public void BudgetsResetForEachRunSlice(string kind)
    {
        using var engine = new Engine(options =>
        {
            if (kind == "statement") options.MaxStatements(100);
            if (kind == "time") options.TimeoutInterval(TimeSpan.FromMilliseconds(50));
            if (kind == "allocation") options.LimitMemory(2_000_000);
        });
        using var scheduler = new Scheduler();
        var aWait = new TaskCompletionSource<object?>();
        var bWait = new TaskCompletionSource<object?>();
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait",
            (_, args, _) => new(args[0].AsBoolean() ? aWait.Task : bWait.Task)));
        var function = engine.Evaluate(kind == "allocation"
            ? "(bad => { wait(bad); if(bad) { let a=[]; while(true) a.push(new Array(1000).fill(1)); } return 42; })"
            : "(bad => { wait(bad); if(bad) { while(true) {} } return 42; })");
        var a = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [true], scheduler);
        var b = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [false], scheduler);
        aWait.SetResult(1);
        scheduler.PumpUntil(() => a.IsCompleted);
        Assert.NotNull(Record.Exception(() => a.GetAwaiter().GetResult()));
        Assert.False(b.IsCompleted);
        Assert.Null(engine.HostContinuationFailure);
        bWait.SetResult(2);
        scheduler.PumpUntil(() => b.IsCompleted);
        Assert.Equal(42, b.GetAwaiter().GetResult().AsNumber());
        Assert.Empty(engine.HostContinuationRuns);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellationLinearizesAtOwnerConsumption(bool cancelBeforeConsumption)
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        using var cancellation = new CancellationTokenSource();
        var conversions = 0;
        var pending = new TaskCompletionSource<object?>();
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait", (_, _, _) => new(pending.Task),
            resultConverter: (_, _) => { conversions++; return 1; }));
        var function = engine.Evaluate("(() => wait())");
        var task = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], scheduler, cancellation.Token);
        pending.SetResult(1);
        scheduler.WaitForPost();
        if (cancelBeforeConsumption) cancellation.Cancel();
        scheduler.PumpUntil(() => task.IsCompleted);
        if (cancelBeforeConsumption)
        {
            Assert.ThrowsAny<OperationCanceledException>(() => task.GetAwaiter().GetResult());
            Assert.Equal(0, conversions);
        }
        else
        {
            cancellation.Cancel();
            Assert.Equal(1, task.GetAwaiter().GetResult().AsNumber());
            Assert.Equal(1, conversions);
        }
        Assert.Empty(engine.HostContinuationRuns);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompletedAndCancelledRunsReleaseContextWhileSharedFunctionSurvives(bool cancel)
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var pending = new TaskCompletionSource<object?>();
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait", (_, _, _) => new(pending.Task)));
        var function = engine.Evaluate("(ctx => {wait(); return ctx.value;})");
        var weak = RunAndRelease(engine, scheduler, function, pending, cancel);
        for (var i = 0; i < 3 && weak.IsAlive; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
        Assert.False(weak.IsAlive);
        Assert.Empty(engine.HostContinuationRuns);
        GC.KeepAlive(function);
        GC.KeepAlive(pending);
    }

    [Fact]
    public void BulkCompletionAndCancellationReleaseEveryContext()
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var pending = new TaskCompletionSource<object?>();
        var conversions = 0;
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait", (_, _, _) => new(pending.Task),
            resultConverter: (_, _) => { conversions++; return 1; }));
        var function = engine.Evaluate("(ctx => {wait(); return ctx.value;})");
        var weak = RunBatchAndRelease(engine, scheduler, function, pending);
        Assert.Equal(64, conversions);
        for (var i = 0; i < 3 && weak.Any(static reference => reference.IsAlive); i++)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        }
        Assert.All(weak, static reference => Assert.False(reference.IsAlive));
        Assert.Empty(engine.HostContinuationRuns);
        GC.KeepAlive(function);
        GC.KeepAlive(pending);
    }

    [Fact]
    public void CancellationReleasesOwnerConverterClosureBeforeClrOperationSettles()
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var pending = new TaskCompletionSource<object?>();
        var function = engine.Evaluate("(ctx => ctx.wait())");
        var weak = CancelWithCapturingConverter(engine, scheduler, function, pending);
        for (var i = 0; i < 3 && weak.IsAlive; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
        Assert.False(weak.IsAlive);
        pending.SetResult(1);
        Assert.Empty(engine.HostContinuationRuns);
        GC.KeepAlive(function);
        GC.KeepAlive(pending);
    }

    [Fact]
    public void CompletedRunDoesNotRetainClrContextInTheRecentWrapperRing()
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var function = engine.Evaluate("(ctx => ctx.Value)");
        var weak = InvokeClrContext(engine, scheduler, function);
        for (var i = 0; i < 3 && weak.IsAlive; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
        Assert.False(weak.IsAlive);
        GC.KeepAlive(function);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference InvokeClrContext(Engine engine, Scheduler scheduler, JsValue function)
    {
        var context = new ClrContext();
        var weak = new WeakReference(context);
        var result = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined,
            [JsValue.FromObject(engine, context)], scheduler, static (_, value) => value.AsNumber());
        Assert.Equal(42, result.GetAwaiter().GetResult());
        return weak;
    }

    private sealed class ClrContext
    {
        public int Value => 42;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CancelWithCapturingConverter(Engine engine, Scheduler scheduler,
        JsValue function, TaskCompletionSource<object?> pending)
    {
        using var cancellation = new CancellationTokenSource();
        var context = new JsObject(engine);
        context.Set("value", 42);
        context.Set("wait", engine.Advanced.CreateHostContinuationFunction("wait", (_, _, _) => new(pending.Task),
            resultConverter: (_, _) => context.Get("value")));
        var weak = new WeakReference(context);
        var task = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [context], scheduler, cancellation.Token);
        cancellation.Cancel();
        scheduler.PumpUntil(() => task.IsCompleted);
        Assert.ThrowsAny<OperationCanceledException>(() => task.GetAwaiter().GetResult());
        return weak;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] RunBatchAndRelease(Engine engine, Scheduler scheduler, JsValue function,
        TaskCompletionSource<object?> pending)
    {
        using var cancellation = new CancellationTokenSource();
        var tasks = new Task<double>[128];
        var weak = new WeakReference[128];
        for (var i = 0; i < tasks.Length; i++)
        {
            var context = new JsObject(engine);
            context.Set("value", i);
            weak[i] = new WeakReference(context);
            tasks[i] = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [context], scheduler,
                static (_, value) => value.AsNumber(), i % 2 == 0 ? cancellation.Token : default);
        }
        cancellation.Cancel();
        scheduler.PumpUntil(() => tasks.Where((_, index) => index % 2 == 0).All(static task => task.IsCompleted));
        pending.SetResult(1);
        scheduler.PumpUntil(() => tasks.All(static task => task.IsCompleted));
        for (var i = 0; i < tasks.Length; i++)
        {
            if (i % 2 == 0) Assert.ThrowsAny<OperationCanceledException>(() => tasks[i].GetAwaiter().GetResult());
            else Assert.Equal(i, tasks[i].GetAwaiter().GetResult());
        }
        return weak;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RunAndRelease(Engine engine, Scheduler scheduler, JsValue function,
        TaskCompletionSource<object?> pending, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var context = new JsObject(engine);
        context.Set("value", 42);
        var weak = new WeakReference(context);
        var task = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [context], scheduler,
            static (_, value) => value.AsNumber(), cancellation.Token);
        if (cancel) cancellation.Cancel();
        else pending.SetResult(1);
        scheduler.PumpUntil(() => task.IsCompleted);
        if (cancel) Assert.ThrowsAny<OperationCanceledException>(() => task.GetAwaiter().GetResult());
        else Assert.Equal(42, task.GetAwaiter().GetResult());
        return weak;
    }

    private sealed class ThrowingCleanup : SuspendData
    {
        internal override void Cleanup(Engine engine) => throw new InvalidOperationException("injected cleanup fault");
    }

    private sealed class ResetFailure : Constraint
    {
        internal bool Armed;
        public override void Check() { }
        public override void Reset() { if (Armed) throw new InvalidOperationException("injected reset fault"); }
    }

    private sealed class Scheduler : IHostContinuationScheduler, IDisposable
    {
        private readonly int _owner = Environment.CurrentManagedThreadId;
        private readonly ConcurrentQueue<Action> _queue = new();
        private readonly AutoResetEvent _posted = new(false);
        internal bool ThrowOnPost;
        internal bool Inline;
        internal bool ThrowOnCheckAccess;
        internal bool RejectCheckAccess;
        internal int CheckAccessCount;
        internal int RejectOnCheckAccessCall = -1;
        internal bool ThrowOnSelectedCheck;
        public bool CheckAccess()
        {
            CheckAccessCount++;
            if (CheckAccessCount == RejectOnCheckAccessCall)
            {
                if (ThrowOnSelectedCheck) throw new InvalidOperationException("injected intermittent access failure");
                return false;
            }
            if (ThrowOnCheckAccess) throw new InvalidOperationException("injected CheckAccess failure");
            return !RejectCheckAccess && Environment.CurrentManagedThreadId == _owner;
        }
        public void Post(Action callback)
        {
            if (ThrowOnPost) throw new InvalidOperationException("injected post failure");
            if (Inline) { callback(); return; }
            _queue.Enqueue(callback);
            _posted.Set();
        }
        internal void WaitForPost() => Assert.True(_posted.WaitOne(TimeSpan.FromSeconds(10)));
        internal void RunOne() { if (_queue.TryDequeue(out var callback)) callback(); }
        internal void PumpUntil(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline);
                if (_queue.TryDequeue(out var callback)) callback();
                else _posted.WaitOne(10);
            }
        }
        public void Dispose() => _posted.Dispose();
    }
}
