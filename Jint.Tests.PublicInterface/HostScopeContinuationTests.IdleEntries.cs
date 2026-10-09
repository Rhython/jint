#nullable enable
#pragma warning disable xUnit1031
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Continuations;
using Jint.Runtime.Interop;

namespace Jint.Tests.PublicInterface;

public sealed partial class HostScopeContinuationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task IdleOwnerCanLoadAndCallScopedWrappersBetweenPendingSlices(bool prepared) => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine(options => options.TimeoutInterval(TimeSpan.FromSeconds(30)));
        using var scheduler = new OwnerScheduler();
        var pending = new Dictionary<string, TaskCompletionSource<string>>();
        var observations = new List<string>();
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction<string, string>(
            "wait", (e, args) =>
            {
                observations.Add("request:" + engine.Advanced.CurrentInvocationScope!.HostState);
                return args[0].AsString();
            }, (key, _) =>
            {
                var source = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                pending.Add(key, source);
                return new ValueTask<string>(source.Task);
            }, (e, value) =>
            {
                observations.Add("result:" + e.Advanced.CurrentInvocationScope!.HostState);
                return JsString.Create(value);
            }));
        var parent = engine.Advanced.CreateScope();
        engine.Execute("""
            var score = 10;
            function run() {
                const before = runId;
                score += Number(wait(runId + '0'));
                const last = wait(runId + '1');
                return before + ':' + runId + ':' + score + ':' + last;
            }
            """, parent);
        var run = engine.GetValue("run", parent);
        var a = Child(engine, parent, "A");
        var b = Child(engine, parent, "B");
        string Convert(Engine e, JsValue value)
        {
            observations.Add("final:" + e.Advanced.CurrentInvocationScope!.HostState);
            return value.AsString();
        }
        var taskA = engine.InvokeWithHostContinuationsAsync(run, JsValue.Undefined, [], a, scheduler, Convert);
        var taskB = engine.InvokeWithHostContinuationsAsync(run, JsValue.Undefined, [], b, scheduler, Convert);
        var identityA = engine.GetHostContinuationIdentity(taskA);
        var identityB = engine.GetHostContinuationIdentity(taskB);

        var module = engine.Advanced.CreateScope();
        module.HostState = "module";
        engine.SetValue("runId", "module", module);
        engine.SetValue("observe", new ClrFunction(engine, "observe", (_, _) =>
        {
            Assert.Same(module, engine.Advanced.CurrentInvocationScope);
            observations.Add("module");
            return JsValue.Undefined;
        }), module);
        const string wrapperSource = "(function(exports) { observe(); exports.value = /ok/.test('ok') ? 7 : 0; exports.read = () => runId; return exports; })";
        var wrapper = prepared
            ? engine.Evaluate(Engine.PrepareScript(wrapperSource), module)
            : engine.Evaluate(wrapperSource, module);
        var exports = new JsObject(engine);
        Assert.Same(exports, engine.Call(wrapper, module, JsValue.Undefined, [exports]));
        engine.SetValue("exports", exports, module);
        if (prepared) engine.Execute(Engine.PrepareScript("var initialized = exports.value + 1;"), module);
        else engine.Execute("var initialized = exports.value + 1;", module);
        Assert.Equal(8, engine.GetValue("initialized", module).AsNumber());
        Assert.Equal("module", engine.Call(module, exports.Get("read")).AsString());
        var newRun = engine.InvokeWithHostContinuationsAsync(exports.Get("read"), JsValue.Undefined, [], module,
            scheduler, static (_, value) => value.AsString());
        Assert.Equal("module", newRun.GetAwaiter().GetResult());
        engine.Advanced.SealObject(exports);
        engine.Advanced.SealObject(module.GlobalObject);
        Assert.True(engine.Advanced.IsObjectSealed(exports));
        Assert.Null(engine.Advanced.CurrentInvocationScope);
        Assert.False(taskA.IsCompleted);
        Assert.False(taskB.IsCompleted);
        Assert.Same(identityA, engine.GetHostContinuationIdentity(taskA));
        Assert.Same(identityB, engine.GetHostContinuationIdentity(taskB));

        pending["B0"].SetResult("2");
        scheduler.RunUntil(() => pending.ContainsKey("B1"));
        Assert.Equal(9, engine.Evaluate("exports.value + 2", module).AsNumber());
        pending["A0"].SetResult("1");
        scheduler.RunUntil(() => pending.ContainsKey("A1"));
        pending["A1"].SetResult("end-A");
        scheduler.RunUntil(() => taskA.IsCompleted);
        pending["B1"].SetResult("end-B");
        scheduler.RunUntil(() => taskB.IsCompleted);
        Assert.Equal("A:A:11:end-A", taskA.GetAwaiter().GetResult());
        Assert.Equal("B:B:12:end-B", taskB.GetAwaiter().GetResult());
        Assert.Equal(10, engine.GetValue("score", parent).AsNumber());
        Assert.Equal(new[] { "request:A", "request:B", "module", "result:B", "request:B",
            "result:A", "request:A", "result:A", "final:A", "result:B", "final:B" }, observations);
        Assert.Null(engine.HostContinuationFailure);
        Assert.Null(engine.Advanced.CurrentInvocationScope);
    });

    [Theory]
    [InlineData("throw new Error('load failed');")]
    [InlineData("wait('initializer');")]
    [InlineData("Promise.resolve(1);")]
    [InlineData("while (true) {}")]
    [InlineData("function invalid(")]
    public Task FailedSynchronousInitializationDoesNotDisturbPendingRun(string source) => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine(options => options.MaxStatements(100));
        using var scheduler = new OwnerScheduler();
        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction<int, int>(
            "wait", (_, _) => { requests++; return 0; }, (_, _) => new ValueTask<int>(pending.Task), static (_, n) => n));
        var parent = engine.Advanced.CreateScope();
        engine.Execute("function run() { const n = wait(); return runId + ':' + (n + 1); }", parent);
        var child = Child(engine, parent, "A");
        var task = engine.InvokeWithHostContinuationsAsync(engine.GetValue("run", parent), JsValue.Undefined, [], child,
            scheduler, static (_, value) => value.AsString());
        var module = engine.Advanced.CreateScope();

        Assert.NotNull(Record.Exception(() => engine.Execute(source, module)));
        Assert.NotNull(Record.Exception(() =>
        {
            var initializer = engine.Evaluate("(function() { " + source + " })", module);
            engine.Call(module, initializer);
        }));
        Assert.Equal(1, requests);
        Assert.False(task.IsCompleted);
        Assert.Null(engine.Advanced.CurrentInvocationScope);
        Assert.Null(engine.HostContinuationFailure);
        Assert.Equal(42, engine.Evaluate("21 * 2", module).AsNumber());
        pending.SetResult(7);
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.Equal("A:8", task.GetAwaiter().GetResult());
    });

    [Fact]
    public Task PendingRunAdmissionRejectsWrongThreadAndLoaderReentryBeforeEffects() => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction<int, int>(
            "wait", static (_, _) => 0, (_, _) => new ValueTask<int>(pending.Task), static (_, n) => n));
        var scope = engine.Advanced.CreateScope();
        var other = engine.Advanced.CreateScope();
        var function = engine.Evaluate("(function() { return wait(); })", scope);
        var synchronous = engine.Evaluate("(function() { return 7; })", other);
        var effects = 0;
        engine.SetValue("effect", new ClrFunction(engine, "effect", (_, _) => { effects++; return 1; }), other);
        engine.SetValue("check", new ClrFunction(engine, "check", (_, _) =>
        {
            Assert.Throws<InvalidOperationException>(() => engine.Evaluate("effect()", other));
            Assert.Throws<InvalidOperationException>(() => engine.Execute(Engine.PrepareScript("effect()"), other));
            Assert.Throws<InvalidOperationException>(() => engine.Call(other, synchronous));
            Assert.Throws<InvalidOperationException>(() => engine.GetValue("effect", other));
            Assert.Throws<InvalidOperationException>(engine.Dispose);
            Assert.Throws<JavaScriptException>(() => engine.Advanced.RegisterPromise());
            return 9;
        }), other);
        var task = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], scope, scheduler);

        Assert.Throws<InvalidOperationException>(() => engine.Evaluate("1"));
        Task.Run(() =>
        {
            Assert.Throws<InvalidOperationException>(() => engine.Evaluate("effect()", other));
            Assert.Throws<InvalidOperationException>(() => engine.Call(other, synchronous));
        }).GetAwaiter().GetResult();
        Assert.Equal(9, engine.Evaluate("check()", other).AsNumber());
        engine.Execute("Object.defineProperty(globalThis, 'guarded', {get() { return check(); }});", other);
        Assert.Equal(9, engine.GetValue("guarded", other).AsNumber());
        Assert.Equal(0, effects);
        Assert.False(task.IsCompleted);
        pending.SetResult(3);
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.Equal(3, task.GetAwaiter().GetResult().AsNumber());
        Assert.Null(engine.HostContinuationFailure);
    });

    [Fact]
    public Task CancellationCleanupWaitsUntilTheSynchronousEntryHasUnwound() => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        using var cancellation = new CancellationTokenSource();
        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction<int, int>(
            "wait", static (_, _) => 0, (_, _) => new ValueTask<int>(pending.Task), static (_, n) => n));
        var parent = engine.Advanced.CreateScope();
        var function = engine.Evaluate("(function() { return runId + ':' + wait(); })", parent);
        var a = Child(engine, parent, "A");
        var b = Child(engine, parent, "B");
        var taskA = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], a, scheduler,
            static (_, value) => value.AsString(), cancellation.Token);
        var taskB = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], b, scheduler,
            static (_, value) => value.AsString());
        var module = engine.Advanced.CreateScope();
        engine.SetValue("cancel", new ClrFunction(engine, "cancel", (_, _) =>
        {
            cancellation.Cancel();
            scheduler.WaitForCallback();
            scheduler.Drain();
            Assert.False(taskA.IsCompleted);
            Assert.Same(module, engine.Advanced.CurrentInvocationScope);
            return 7;
        }), module);

        Assert.Equal(8, engine.Evaluate("cancel() + 1", module).AsNumber());
        Assert.ThrowsAny<OperationCanceledException>(() => taskA.GetAwaiter().GetResult());
        Assert.False(taskB.IsCompleted);
        Assert.Null(engine.Advanced.CurrentInvocationScope);
        Assert.Null(engine.HostContinuationFailure);
        pending.SetResult(9);
        scheduler.RunUntil(() => taskB.IsCompleted);
        Assert.Equal("B:9", taskB.GetAwaiter().GetResult());
        scheduler.Drain();
    });
}
