#nullable enable
// Tests pump the original owner queue before inspecting completed tasks.
#pragma warning disable xUnit1031
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime.Continuations;

namespace Jint.Tests.PublicInterface;

public sealed partial class HostScopeContinuationTests
{
    [Fact]
    public Task ReverseMultiWaitRunsKeepScopeThroughLexicalBridgeAndAllConverters() => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        var requests = new Dictionary<string, TaskCompletionSource<string>>();
        var observed = new List<string>();
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction<string, string>(
            "wait", (_, args) =>
            {
                var key = args[0].AsString();
                observed.Add("request:" + engine.Advanced.CurrentInvocationScope!.HostState + ":" + key);
                return key;
            },
            (key, _) =>
            {
                var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                requests.Add(key, pending);
                return new ValueTask<string>(pending.Task);
            },
            (e, value) =>
            {
                observed.Add("result:" + e.Advanced.CurrentInvocationScope!.HostState + ":" + value);
                return JsString.Create(value);
            }));
        engine.Execute("var runId = 'legacy'; function bridge(f) { return f(); }");
        var parent = engine.Advanced.CreateScope();
        engine.Execute(Engine.PrepareScript("""
            var x = 10;
            let captured = 3;
            function helper() { return runId + ':' + captured; }
            function run(ctx) {
                var initial = runId;
                x += ctx.delta;
                var first = wait(runId + '0');
                var second = wait(runId + '1');
                return initial + ':' + runId + ':' + x + ':' + first + ':' + second + ':' + bridge(helper);
            }
            """), parent);
        var function = engine.GetValue("run", parent);
        var a = Child(engine, parent, "A");
        var b = Child(engine, parent, "B");
        var aContext = new JsObject(engine);
        aContext.Set("delta", 1);
        var bContext = new JsObject(engine);
        bContext.Set("delta", 2);
        JsValue[] arguments = [aContext];
        string Convert(Engine e, JsValue result)
        {
            var id = (string) e.Advanced.CurrentInvocationScope!.HostState!;
            observed.Add("final:" + id);
            return id + "=" + result.AsString();
        }
        var taskA = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, arguments, a, scheduler, Convert);
        arguments[0] = bContext;
        var taskB = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [bContext], b, scheduler, Convert);
        Assert.Null(engine.Advanced.CurrentInvocationScope);
        Assert.NotSame(engine.GetHostContinuationIdentity(taskA), engine.GetHostContinuationIdentity(taskB));
        foreach (var id in new[] { "B", "A" })
        {
            requests[id + "0"].SetResult(id + "-first");
            scheduler.RunUntil(() => requests.ContainsKey(id + "1"));
            Assert.Null(engine.Advanced.CurrentInvocationScope);
        }
        requests["A1"].SetResult("A-second");
        scheduler.RunUntil(() => taskA.IsCompleted);
        requests["B1"].SetResult("B-second");
        scheduler.RunUntil(() => taskB.IsCompleted);
        Assert.Equal("A=A:A:11:A-first:A-second:A:3", taskA.GetAwaiter().GetResult());
        Assert.Equal("B=B:B:12:B-first:B-second:B:3", taskB.GetAwaiter().GetResult());
        Assert.Equal(10, engine.GetValue("x", parent).AsNumber());
        Assert.Equal(new[] {
            "request:A:A0", "request:B:B0", "result:B:B-first", "request:B:B1",
            "result:A:A-first", "request:A:A1", "result:A:A-second", "final:A",
            "result:B:B-second", "final:B"
        }, observed);
        Assert.Null(engine.Advanced.CurrentInvocationScope);
    });

    [Fact]
    public Task SuspendedCompoundAssignmentRetainsOriginalScopeReferenceAndRead() => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        var pending = new Dictionary<string, TaskCompletionSource<int>>();
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction<string, int>(
            "wait", static (_, args) => args[0].AsString(),
            (id, _) =>
            {
                var source = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                pending.Add(id, source);
                return new ValueTask<int>(source.Task);
            }, static (_, value) => value));
        var parent = engine.Advanced.CreateScope();
        engine.Execute(Engine.PrepareScript("""
            var reads = { count: 0 };
            Object.defineProperty(globalThis, 'x', { get() { reads.count++; return 10; }, configurable: true });
            function run() { x += wait(runId); return runId + ':' + x; }
            """), parent);
        var function = engine.GetValue("run", parent);
        var a = Child(engine, parent, "A");
        var b = Child(engine, parent, "B");
        var taskA = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], a, scheduler, static (_, v) => v.AsString());
        var taskB = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], b, scheduler, static (_, v) => v.AsString());
        pending["B"].SetResult(2);
        scheduler.RunUntil(() => taskB.IsCompleted);
        pending["A"].SetResult(1);
        scheduler.RunUntil(() => taskA.IsCompleted);
        Assert.Equal("A:11", taskA.GetAwaiter().GetResult());
        Assert.Equal("B:12", taskB.GetAwaiter().GetResult());
        Assert.Equal(2, engine.GetValue("reads", parent).AsObject().Get("count").AsNumber());
    });

    [Fact]
    public Task StatementBudgetResetsPerScopeSliceAndStillLimitsOneSlice() => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine(options => options.MaxStatements(100));
        using var scheduler = new OwnerScheduler();
        var calls = 0;
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction<int, int>(
            "wait", static (_, _) => 0,
            (_, _) => { calls++; return ValueTask.FromResult(1); }, static (_, value) => value));
        var parent = engine.Advanced.CreateScope();
        engine.Execute(Engine.PrepareScript("""
            function run() {
                let sum = 0;
                for (let round = 0; round < 5; round++) {
                    for (let i = 0; i < 20; i++) sum++;
                    wait();
                }
                return runId + ':' + sum;
            }
            function tooLong() { let sum = 0; for (let i = 0; i < 200; i++) sum++; return sum; }
            """), parent);
        var function = engine.GetValue("run", parent);
        var tooLong = engine.GetValue("tooLong", parent);
        var a = Child(engine, parent, "A");
        var b = Child(engine, parent, "B");
        var taskA = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], a, scheduler,
            (e, value) => { Assert.Same(a, e.Advanced.CurrentInvocationScope); return value.AsString(); });
        var taskB = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], b, scheduler,
            (e, value) => { Assert.Same(b, e.Advanced.CurrentInvocationScope); return value.AsString(); });
        var bad = engine.InvokeWithHostContinuationsAsync(tooLong, JsValue.Undefined, [], a, scheduler);
        Assert.Throws<Jint.Runtime.StatementsCountOverflowException>(() => bad.GetAwaiter().GetResult());
        scheduler.RunUntil(() => taskA.IsCompleted && taskB.IsCompleted);
        Assert.Equal("A:100", taskA.GetAwaiter().GetResult());
        Assert.Equal("B:100", taskB.GetAwaiter().GetResult());
        Assert.Equal(10, calls);
        Assert.Null(engine.HostContinuationFailure);
        Assert.Null(engine.Advanced.CurrentInvocationScope);
    });

    [Fact]
    public Task ScopedContinuationRejectsReentryAndForeignValuesBeforeEffects() => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine();
        using var other = new Engine();
        using var scheduler = new OwnerScheduler();
        var parent = engine.Advanced.CreateScope();
        var child = Child(engine, parent, "A");
        var checks = 0;
        JsValue? function = null;
        engine.SetValue("check", new Action(() =>
        {
            Assert.Same(child, engine.Advanced.CurrentInvocationScope);
            Assert.Throws<InvalidOperationException>(() => engine.Evaluate(Engine.PrepareScript("1"), child));
            Assert.Throws<InvalidOperationException>(() => engine.GetValue("runId"));
            Assert.Throws<InvalidOperationException>(() => { _ = engine.InvokeWithHostContinuationsAsync(
                function!, JsValue.Undefined, [], child, scheduler); });
            checks++;
        }));
        engine.Execute(Engine.PrepareScript("function run() { check(); return runId; }"), parent);
        function = engine.GetValue("run", parent);
        Assert.Throws<InvalidOperationException>(() => { _ = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], scheduler); });
        Assert.Throws<InvalidOperationException>(() => { _ = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], other.Advanced.CreateScope(), scheduler); });
        Assert.Throws<InvalidOperationException>(() => { _ = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [new JsObject(other)], child, scheduler); });
        Assert.Equal(0, checks);
        var result = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], child, scheduler,
            (e, v) => { Assert.Same(child, e.Advanced.CurrentInvocationScope); return v.AsString(); });
        Assert.Equal("A", result.GetAwaiter().GetResult());
        Assert.Equal(1, checks);
        Assert.Null(engine.Advanced.CurrentInvocationScope);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ConverterFailureClearsEnvelopeAndLeavesSiblingScopeUsable(bool finalConverter) => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        var pending = new Dictionary<string, TaskCompletionSource<string>>();
        var failure = new InvalidOperationException("conversion");
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction<string, string>(
            "wait", static (_, args) => args[0].AsString(),
            (id, _) =>
            {
                var source = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                pending.Add(id, source);
                return new ValueTask<string>(source.Task);
            },
            (e, value) =>
            {
                var id = (string) e.Advanced.CurrentInvocationScope!.HostState!;
                Assert.Equal(id, value);
                if (!finalConverter && id == "A") throw failure;
                return JsString.Create(value);
            }));
        var parent = engine.Advanced.CreateScope();
        engine.Execute(Engine.PrepareScript("function run() { return wait(runId); }"), parent);
        var function = engine.GetValue("run", parent);
        var a = Child(engine, parent, "A");
        var b = Child(engine, parent, "B");
        var taskA = engine.InvokeWithHostContinuationsAsync<string>(function, JsValue.Undefined, [], a, scheduler,
            (e, value) => { Assert.Same(a, e.Advanced.CurrentInvocationScope); if (finalConverter) throw failure; return value.AsString(); });
        var taskB = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], b, scheduler,
            (e, value) => { Assert.Same(b, e.Advanced.CurrentInvocationScope); return value.AsString(); });
        pending["A"].SetResult("A");
        scheduler.RunUntil(() => taskA.IsCompleted);
        Assert.Same(failure, Record.Exception(() => taskA.GetAwaiter().GetResult()));
        Assert.Null(engine.Advanced.CurrentInvocationScope);
        Assert.Equal(finalConverter ? HostContinuationFailurePhase.CompletionConversion : HostContinuationFailurePhase.ResultConversion,
            engine.GetHostContinuationIdentity(taskA)!.LastDiagnostic!.Phase);
        Assert.False(taskB.IsCompleted);
        pending["B"].SetResult("B");
        scheduler.RunUntil(() => taskB.IsCompleted);
        Assert.Equal("B", taskB.GetAwaiter().GetResult());
        Assert.Null(engine.HostContinuationFailure);
        Assert.Null(engine.Advanced.CurrentInvocationScope);
    });

    [Theory]
    [InlineData("function run(x = wait()) { return x; }")]
    [InlineData("function run() { return [1].map(wait); }")]
    [InlineData("function run() { return wait.call(null); }")]
    [InlineData("function run() { function C() { wait(); } return new C(); }")]
    [InlineData("function run() { return 'x'.replace(/x/, wait); }")]
    [InlineData("function run() { return new Map([['x', 1]]).forEach(wait); }")]
    [InlineData("function run() { return new Uint8Array([1]).map(wait); }")]
    [InlineData("function run() { return Iterator.from([1]).map(wait).toArray(); }")]
    [InlineData("function run() { class C extends wait() {} return C; }")]
    [InlineData("function run() { class C { [wait()]() {} } return C; }")]
    [InlineData("function run() { class C { static value = wait(); } return C; }")]
    [InlineData("function run() { class C { value = wait(); } return new C(); }")]
    public Task UnsupportedScopedEffectIsRejectedBeforeRequestConversion(string source) => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        var requests = 0;
        var operations = 0;
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction<int, int>(
            "wait", (_, _) => { requests++; return 1; },
            (_, _) => { operations++; return ValueTask.FromResult(1); }, static (_, value) => value));
        var parent = engine.Advanced.CreateScope();
        engine.Execute(Engine.PrepareScript(source), parent);
        var child = Child(engine, parent, "A");
        var result = engine.InvokeWithHostContinuationsAsync(engine.GetValue("run", parent), JsValue.Undefined, [], child, scheduler);
        Assert.Throws<Jint.Runtime.JavaScriptException>(() => result.GetAwaiter().GetResult());
        Assert.Equal(0, requests);
        Assert.Equal(0, operations);
        Assert.Null(engine.Advanced.CurrentInvocationScope);
        Assert.Null(engine.HostContinuationFailure);
    });

    [Fact]
    public Task ScopedHostTagSuspendsLikeDirectCall() => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        var requests = 0;
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction<string, string>(
            "wait", (_, args) =>
            {
                requests++;
                return ((JsArray) args[0])[0].AsString() + args[1].ToString();
            },
            static (request, _) => ValueTask.FromResult(request + ":" + "done"), static (_, value) => JsString.Create(value)));
        var parent = engine.Advanced.CreateScope();
        engine.Execute(Engine.PrepareScript("function run() { return wait`text${1}`; }"), parent);
        var child = Child(engine, parent, "A");
        var result = engine.InvokeWithHostContinuationsAsync(engine.GetValue("run", parent), JsValue.Undefined, [], child, scheduler, static (_, value) => value.AsString());
        scheduler.RunUntil(() => result.IsCompleted);
        Assert.Equal("text1:done", result.GetAwaiter().GetResult());
        Assert.Equal(1, requests);
        Assert.Null(engine.Advanced.CurrentInvocationScope);
        Assert.Null(engine.HostContinuationFailure);
    });

    [Theory]
    [InlineData("var alias = eval; return alias(effect());")]
    [InlineData("var alias = Function; return alias(effect());")]
    [InlineData("var alias = Promise.resolve; return alias(effect());")]
    [InlineData("var alias = Proxy.revocable; return alias(effect(), {});")]
    public Task UnsupportedContinuationAliasRejectsBeforeArgumentEffects(string body) => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        var effects = 0;
        engine.SetValue("effect", new Action(() => effects++));
        var parent = engine.Advanced.CreateScope();
        engine.Execute(Engine.PrepareScript("function run() { " + body + " }"), parent);
        var child = Child(engine, parent, "A");
        var result = engine.InvokeWithHostContinuationsAsync(engine.GetValue("run", parent), JsValue.Undefined, [], child, scheduler);
        Assert.Throws<NotSupportedException>(() => result.GetAwaiter().GetResult());
        Assert.Equal(0, effects);
        Assert.Null(engine.Advanced.CurrentInvocationScope);
        Assert.Null(engine.HostContinuationFailure);
    });

    [Fact]
    public Task CommonBuiltInsSurviveInterleavedScopedWaits() => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        var pending = new Dictionary<string, TaskCompletionSource<int>>();
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction<string, int>(
            "wait", static (_, args) => args[0].AsString(),
            (id, _) =>
            {
                var source = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                pending.Add(id, source);
                return new ValueTask<int>(source.Task);
            }, static (_, value) => value));
        var parent = engine.Advanced.CreateScope();
        engine.Execute("""
            var shared = new Map();
            function tag(parts, value) { return parts[0] + value; }
            function run() {
                const pattern = /a/g;
                const local = new Map([['id', runId]]);
                const bytes = new Uint8Array([1, 2]);
                const big = 3n;
                class Base { value() { return runId; } }
                class Child extends Base { #id = runId; value() { return this.#id + super.value(); } }
                const instance = new Child();
                pattern.test('aa');
                shared.set(runId, 'started');
                const reply = tag`reply:${wait(runId)}`;
                pattern.test('aa');
                shared.set(runId, reply);
                return [local.get('id'), instance.value(), pattern.lastIndex,
                    bytes.map(x => x + 1).join(','), big + 1n, reply,
                    'x'.replace(/x/, () => runId)].join(':');
            }
            """, parent);
        var function = engine.GetValue("run", parent);
        var a = Child(engine, parent, "A");
        var b = Child(engine, parent, "B");
        var taskA = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], a, scheduler, static (_, v) => v.AsString());
        var taskB = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], b, scheduler, static (_, v) => v.AsString());
        pending["B"].SetResult(2);
        scheduler.RunUntil(() => taskB.IsCompleted);
        pending["A"].SetResult(1);
        scheduler.RunUntil(() => taskA.IsCompleted);
        Assert.Equal("A:AA:2:2,3:4:reply:1:A", taskA.GetAwaiter().GetResult());
        Assert.Equal("B:BB:2:2,3:4:reply:2:B", taskB.GetAwaiter().GetResult());
        Assert.Equal("reply:1,reply:2", engine.Evaluate("[shared.get('A'), shared.get('B')].join(',')", parent).AsString());
        Assert.Null(engine.Advanced.CurrentInvocationScope);
        Assert.Null(engine.HostContinuationFailure);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FatalFaultReleasesPendingRunOnTheNextOwnerBoundary(bool backgroundSchedulerFault) => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction<int, int>(
            "wait", static (_, _) => 0, (_, _) => new ValueTask<int>(pending.Task), static (_, value) => value));
        engine.SetValue("fatal", new FatalObject(engine));
        var parent = engine.Advanced.CreateScope();
        engine.Execute(Engine.PrepareScript("function run(ctx) { var before = ctx.value; return runId + ':' + before + ':' + wait(); } function fail() { return fatal.value; }"), parent);
        var function = engine.GetValue("run", parent);
        var fail = engine.GetValue("fail", parent);
        var faultScope = Child(engine, parent, "fault");
        var probe = StartCollectibleRun(engine, function, parent, scheduler, CancellationToken.None);
        if (backgroundSchedulerFault)
        {
            pending.SetResult(1);
            scheduler.WaitForCallback();
            var callback = scheduler.TakeCallback();
            DedicatedThread.Run(callback);
            // 对外的任务在线程池上转换结果，回调返回时未必已经完成。
            Assert.True(SpinWait.SpinUntil(() => probe.Task.IsCompleted, TimeSpan.FromSeconds(10)));
            // The wrong thread publishes the task fault; it cannot touch the JS frames.
            // The next owner entry cleans them before reporting the disabled runtime.
            Assert.Throws<InvalidOperationException>(() => engine.GetValue("anything", parent));
        }
        else
        {
            var failed = engine.InvokeWithHostContinuationsAsync(fail, JsValue.Undefined, [], faultScope, scheduler);
            Assert.Throws<InvalidOperationException>(() => failed.GetAwaiter().GetResult());
        }
        Assert.Throws<InvalidOperationException>(() => probe.Task.GetAwaiter().GetResult());
        Assert.NotNull(engine.HostContinuationFailure);
        Assert.True(engine.GetHostContinuationIdentity(probe.Task)!.LastDiagnostic!.DisablesEngine);
        CollectUntilDead(probe.Child, probe.Context, probe.HostState);
        GC.KeepAlive(probe.Task);
        GC.KeepAlive(pending);
        GC.KeepAlive(function);
        GC.KeepAlive(parent);
        GC.KeepAlive(engine);
    });

    [Theory]
    [InlineData("cancel")]
    [InlineData("throw")]
    public Task EndingOneScopeRunPreservesSiblingAndDiscardsLateCompletion(string ending) => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        using var cancel = new CancellationTokenSource();
        var pending = new Dictionary<string, TaskCompletionSource<string>>();
        var converted = new List<string>();
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction<string, string>(
            "wait", static (_, args) => args[0].AsString(),
            (id, _) =>
            {
                var source = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                pending.Add(id, source);
                return new ValueTask<string>(source.Task);
            },
            (e, value) => { converted.Add((string) e.Advanced.CurrentInvocationScope!.HostState!); return JsString.Create(value); }));
        var parent = engine.Advanced.CreateScope();
        engine.Execute(Engine.PrepareScript("function run() { var reply = wait(runId); if (runId === 'A') throw Error('A'); return runId + reply; }"), parent);
        var function = engine.GetValue("run", parent);
        var a = Child(engine, parent, "A");
        var taskA = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], a, scheduler,
            static (_, value) => value.AsString(), cancel.Token);
        // Pure value construction on an idle owner turn must work with A already suspended.
        var b = Child(engine, parent, "B");
        var taskB = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], b, scheduler,
            (e, value) => { Assert.Same(b, e.Advanced.CurrentInvocationScope); return value.AsString(); });
        if (ending == "cancel") cancel.Cancel();
        else pending["A"].SetResult("bad");
        scheduler.RunUntil(() => taskA.IsCompleted);
        if (ending == "cancel") Assert.ThrowsAny<OperationCanceledException>(() => taskA.GetAwaiter().GetResult());
        else Assert.Throws<Jint.Runtime.JavaScriptException>(() => taskA.GetAwaiter().GetResult());
        Assert.False(taskB.IsCompleted);
        Assert.Null(engine.Advanced.CurrentInvocationScope);
        pending["B"].SetResult("-ok");
        scheduler.RunUntil(() => taskB.IsCompleted);
        Assert.Equal("B-ok", taskB.GetAwaiter().GetResult());
        if (ending == "cancel")
        {
            pending["A"].SetResult("late");
            scheduler.Drain();
            Assert.Equal(["B"], converted);
        }
        else Assert.Equal(["A", "B"], converted);
        Assert.Null(engine.HostContinuationFailure);
        Assert.Null(engine.Advanced.CurrentInvocationScope);
    });

    [Theory]
    [InlineData("complete")]
    [InlineData("cancel")]
    [InlineData("dispose")]
    public Task TerminalRunReleasesChildContextAndConverterWithCatalogAndTaskAlive(string terminal) => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        using var cancel = new CancellationTokenSource();
        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var conversions = 0;
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction<int, int>(
            "wait", static (_, _) => 0, (_, _) => new ValueTask<int>(pending.Task),
            (_, value) => { conversions++; return value; }));
        var parent = engine.Advanced.CreateScope();
        engine.Execute(Engine.PrepareScript("function run(ctx) { var before = ctx.value; return runId + ':' + before + ':' + wait(); }"), parent);
        var function = engine.GetValue("run", parent);
        var probe = StartCollectibleRun(engine, function, parent, scheduler, cancel.Token);
        Assert.False(probe.Task.IsCompleted);
        if (terminal == "complete") pending.SetResult(7);
        else if (terminal == "cancel") cancel.Cancel();
        else engine.Dispose();
        scheduler.RunUntil(() => probe.Task.IsCompleted);
        if (terminal == "complete") Assert.Equal("A:9:7", probe.Task.GetAwaiter().GetResult());
        else if (terminal == "cancel") Assert.ThrowsAny<OperationCanceledException>(() => probe.Task.GetAwaiter().GetResult());
        else Assert.Throws<ObjectDisposedException>(() => probe.Task.GetAwaiter().GetResult());
        CollectUntilDead(probe.Child, probe.Context, probe.HostState);
        if (terminal != "complete")
        {
            pending.SetResult(7);
            scheduler.Drain();
            Assert.Equal(0, conversions);
        }
        Assert.Null(engine.Advanced.CurrentInvocationScope);
        GC.KeepAlive(probe.Task);
        GC.KeepAlive(pending);
        GC.KeepAlive(function);
        GC.KeepAlive(parent);
        GC.KeepAlive(engine);
    });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (Task<string> Task, WeakReference Child, WeakReference Context, WeakReference HostState) StartCollectibleRun(
        Engine engine, JsValue function, JsScope parent, OwnerScheduler scheduler, CancellationToken token)
    {
        var child = Child(engine, parent, "A");
        var state = new object();
        child.HostState = state;
        var context = new JsObject(engine);
        context.Set("value", 9);
        var task = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [context], child, scheduler,
            (e, value) => { Assert.Same(state, e.Advanced.CurrentInvocationScope!.HostState); return value.AsString(); }, token);
        return (task, new WeakReference(child), new WeakReference(context), new WeakReference(state));
    }

    private static void CollectUntilDead(params WeakReference[] references)
    {
        for (var i = 0; i < 10 && references.Any(r => r.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.All(references, r => Assert.False(r.IsAlive));
    }

    private static JsScope Child(Engine engine, JsScope parent, string id)
    {
        var child = engine.Advanced.CreateScope(parent.GlobalObject);
        child.HostState = id;
        engine.SetValue("runId", JsString.Create(id), child);
        return child;
    }

    private sealed class OwnerScheduler : IHostContinuationScheduler, IDisposable
    {
        private readonly int _owner = Environment.CurrentManagedThreadId;
        private readonly ConcurrentQueue<Action> _queue = new();
        private readonly AutoResetEvent _posted = new(false);
        public bool CheckAccess() => Environment.CurrentManagedThreadId == _owner;
        public Action TakeCallback() { Assert.True(_queue.TryDequeue(out var callback)); return callback!; }
        public void WaitForCallback()
        {
            if (!_posted.WaitOne(TimeSpan.FromSeconds(10))) throw new TimeoutException("No owner callback was posted.");
        }
        public void Post(Action callback) { _queue.Enqueue(callback); _posted.Set(); }
        public void RunUntil(Func<bool> complete)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!complete())
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("Owner scheduler timed out.");
                if (_queue.TryDequeue(out var callback)) callback();
                else _posted.WaitOne(10);
            }
        }
        public void Drain() { while (_queue.TryDequeue(out var callback)) callback(); }
        public void Dispose() => _posted.Dispose();
    }

    private sealed class FatalObject : ObjectInstance
    {
        internal FatalObject(Engine engine) : base(engine) { }
        public override JsValue Get(JsValue property, JsValue receiver)
            => throw new InvalidOperationException("Unclassified host getter failure.");
    }
}
