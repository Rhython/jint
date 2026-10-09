#nullable enable
#pragma warning disable xUnit1031
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Jint.Native;
using Jint.Runtime.Continuations;
using Jint.Runtime.Interop;

namespace Jint.Tests.Runtime;

public sealed class HostScopeContinuationIntegrityTests
{
    [Fact]
    public Task FatalFailureDuringIdleScopedInitializationDefersPhysicalCleanup() => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var pending = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait", (_, _, _) => new(pending.Task)));
        var parent = engine.Advanced.CreateScope();
        var function = engine.Evaluate("(function() { return wait(); })", parent);
        var task = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], parent, scheduler);
        var module = engine.Advanced.CreateScope();
        var checkedFrames = false;
        engine.SetValue("fail", new ClrFunction(engine, "fail", (_, _) =>
        {
            var context = engine.ExecutionContext;
            var stackCount = engine.CallStack.Count;
            Assert.True(engine.IsEvaluationInProgress);
            engine.DisableHostContinuations(new InvalidOperationException("injected scheduler failure"));
            Assert.Same(context.LexicalEnvironment, engine.ExecutionContext.LexicalEnvironment);
            Assert.Equal(stackCount, engine.CallStack.Count);
            Assert.True(engine.IsEvaluationInProgress);
            Assert.Same(module, engine.Advanced.CurrentInvocationScope);
            Assert.Single(engine.HostContinuationRuns);
            checkedFrames = true;
            return JsValue.Undefined;
        }), module);

        Assert.Throws<InvalidOperationException>(() => engine.Execute("function initialize() { fail(); } initialize();", module));
        Assert.True(checkedFrames);
        Assert.Throws<InvalidOperationException>(() => task.GetAwaiter().GetResult());
        Assert.Empty(engine.HostContinuationRuns);
        Assert.Equal(0, engine.CallStack.Count);
        Assert.False(engine.IsEvaluationInProgress);
        Assert.Null(engine.ActiveHostContinuationRun);
        Assert.Null(engine.Advanced.CurrentInvocationScope);
    });

    [Fact]
    public Task FatalPhysicalContextCorruptionReleasesScopesWithoutDispose() => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var aPending = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bPending = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction(
            "wait", (_, _, _) => new ValueTask<object?>(
                (string) engine.Advanced.CurrentInvocationScope!.HostState! == "A" ? aPending.Task : bPending.Task),
            resultConverter: (e, _) =>
            {
                if ((string) e.Advanced.CurrentInvocationScope!.HostState! == "A")
                    e.EnterExecutionContext(e.ExecutionContext);
                return 1;
            }));
        var parent = engine.Advanced.CreateScope();
        engine.Execute(Engine.PrepareScript("function run(ctx) { var before = ctx.value; return runId + ':' + before + ':' + wait(); }"), parent);
        var function = engine.GetValue("run", parent);
        var a = Start(engine, scheduler, parent, function, "A");
        var b = Start(engine, scheduler, parent, function, "B");
        aPending.SetResult(1);
        scheduler.PumpUntil(() => a.Task.IsCompleted && b.Task.IsCompleted);
        Assert.Throws<InvalidOperationException>(() => a.Task.GetAwaiter().GetResult());
        Assert.Throws<InvalidOperationException>(() => b.Task.GetAwaiter().GetResult());
        Assert.NotNull(engine.HostContinuationFailure);
        Assert.Empty(engine.HostContinuationRuns);
        Assert.Equal(0, engine.CallStack.Count);
        Assert.False(engine.IsEvaluationInProgress);
        Assert.Null(engine.Advanced.CurrentInvocationScope);
        for (var i = 0; i < 10 && (a.Child.IsAlive || b.Child.IsAlive || a.Context.IsAlive || b.Context.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.False(a.Child.IsAlive);
        Assert.False(b.Child.IsAlive);
        Assert.False(a.Context.IsAlive);
        Assert.False(b.Context.IsAlive);
        GC.KeepAlive(a.Task);
        GC.KeepAlive(b.Task);
        GC.KeepAlive(aPending);
        GC.KeepAlive(bPending);
        GC.KeepAlive(function);
        GC.KeepAlive(parent);
        GC.KeepAlive(engine);
    });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (Task<string> Task, WeakReference Child, WeakReference Context) Start(
        Engine engine, Scheduler scheduler, JsScope parent, JsValue function, string id)
    {
        var child = engine.Advanced.CreateScope(parent.GlobalObject);
        engine.SetValue("runId", id, child);
        child.HostState = id;
        var context = new JsObject(engine);
        context.Set("value", 9);
        var task = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [context], child, scheduler,
            (e, value) => { Assert.Same(child, e.Advanced.CurrentInvocationScope); return value.AsString(); });
        return (task, new WeakReference(child), new WeakReference(context));
    }

    private sealed class Scheduler : IHostContinuationScheduler, IDisposable
    {
        private readonly int _owner = Environment.CurrentManagedThreadId;
        private readonly ConcurrentQueue<Action> _queue = new();
        private readonly AutoResetEvent _posted = new(false);
        public bool CheckAccess() => Environment.CurrentManagedThreadId == _owner;
        public void Post(Action callback) { _queue.Enqueue(callback); _posted.Set(); }
        internal void PumpUntil(Func<bool> done)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!done())
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("Owner scheduler timed out.");
                if (_queue.TryDequeue(out var callback)) callback();
                else _posted.WaitOne(10);
            }
        }
        public void Dispose() => _posted.Dispose();
    }
}
