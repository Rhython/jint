#nullable enable
#pragma warning disable xUnit1031
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Continuations;
using Jint.Runtime.Interop;

namespace Jint.Tests.PublicInterface;

public sealed class HostScopedAwaitableTests
{
    [Theory]
    [InlineData("function run(x = load()) { return x; }")]
    [InlineData("function run() { return [1].map(load); }")]
    [InlineData("function run() { return load.call(null); }")]
    [InlineData("function run() { return load.apply(null, []); }")]
    [InlineData("function run() { return load.bind(null)(); }")]
    [InlineData("function run() { return ({get value() { return load(); }}).value; }")]
    [InlineData("function run() { function C() { load(); } return new C(); }")]
    public Task UnsupportedDelegateSuspensionBoundaryRejectsBeforeBody(string source) => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var service = new Service();
        engine.SetValue("load", new Func<Task<string>>(service.LoadTask));
        var scope = engine.Advanced.CreateScope();
        engine.Execute(source, scope);
        var task = engine.InvokeWithHostContinuationsAsync(engine.GetValue("run", scope), JsValue.Undefined, [], scope, scheduler);
        Assert.Throws<JavaScriptException>(() => task.GetAwaiter().GetResult());
        Assert.Equal(0, service.Calls);
        Assert.Null(engine.Advanced.CurrentInvocationScope);
        Assert.Null(engine.HostContinuationFailure);
    });

    [Fact]
    public Task TypedTaskConverterCannotAuthorizeForbiddenScopedEffect() => DedicatedThread.RunAsync(() =>
    {
        foreach (var source in new[] {
            "function run(x = api.LoadTask()) { return x; }",
            "function run() { return ({get value() { return api.LoadTask(); }}).value; }",
            "function run() { function C() { api.LoadTask(); } return new C(); }"
        })
        {
            using var scheduler = new Scheduler();
            var converter = new TaskConverter();
            using var engine = new Engine(options => options.AddObjectConverter(converter, typeof(Task)));
            var service = new Service();
            engine.SetValue("api", service);
            var scope = engine.Advanced.CreateScope();
            engine.Execute(source, scope);
            var task = engine.InvokeWithHostContinuationsAsync(engine.GetValue("run", scope), JsValue.Undefined, [], scope, scheduler);
            Assert.Throws<JavaScriptException>(() => task.GetAwaiter().GetResult());
            Assert.Equal(0, service.Calls);
            Assert.Equal(0, converter.Calls);
            Assert.Null(engine.HostContinuationFailure);
        }
    });

    [Fact]
    public Task TypedTaskConverterStillOwnsConversionAtLegalScopedEffect() => DedicatedThread.RunAsync(() =>
    {
        var converter = new TaskConverter();
        using var engine = new Engine(options => options.AddObjectConverter(converter, typeof(Task)));
        using var scheduler = new Scheduler();
        var service = new Service();
        engine.SetValue("api", service);
        var scope = engine.Advanced.CreateScope();
        engine.Execute("function run() { return api.LoadTask(); }", scope);
        var task = engine.InvokeWithHostContinuationsAsync(engine.GetValue("run", scope), JsValue.Undefined, [], scope, scheduler,
            static (_, value) => value.AsString());
        Assert.True(task.IsCompleted);
        Assert.Equal("converted", task.GetAwaiter().GetResult());
        Assert.Equal(1, service.Calls);
        Assert.Equal(1, converter.Calls);
    });

    [Fact]
    public Task NestedScopedTaskAndValueTaskDelegatesResumeInReverseOrder() => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var pending = new Dictionary<string, TaskCompletionSource<string>>();
        Task<string> Start(string kind, string id)
        {
            Assert.Equal(id, engine.Advanced.CurrentInvocationScope!.HostState);
            var source = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.Add(kind + id, source);
            return source.Task;
        }
        engine.SetValue("taskLoad", new Func<string, Task<string>>(id => Start("task", id)));
        engine.SetValue("valueLoad", new Func<string, ValueTask<string>>(id => new ValueTask<string>(Start("value", id))));
        var parent = engine.Advanced.CreateScope();
        engine.Execute("""
            function helper(kind) { return kind === 'task' ? taskLoad(runId) : valueLoad(runId); }
            function run() { var first = helper('task'); var second = helper('value'); return runId + ':' + first + ':' + second; }
            """, parent);
        var function = engine.GetValue("run", parent);
        var a = engine.Advanced.CreateScope(parent.GlobalObject);
        engine.SetValue("runId", "A", a);
        a.HostState = "A";
        var taskA = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], a, scheduler,
            (e, result) => { Assert.Same(a, e.Advanced.CurrentInvocationScope); return result.AsString(); });
        var b = engine.Advanced.CreateScope(parent.GlobalObject);
        engine.SetValue("runId", "B", b);
        b.HostState = "B";
        var taskB = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], b, scheduler,
            (e, result) => { Assert.Same(b, e.Advanced.CurrentInvocationScope); return result.AsString(); });
        pending["taskB"].SetResult("TB");
        scheduler.PumpUntil(() => pending.ContainsKey("valueB"));
        pending["taskA"].SetResult("TA");
        scheduler.PumpUntil(() => pending.ContainsKey("valueA"));
        pending["valueB"].SetResult("VB");
        scheduler.PumpUntil(() => taskB.IsCompleted);
        pending["valueA"].SetResult("VA");
        scheduler.PumpUntil(() => taskA.IsCompleted);
        Assert.Equal("A:TA:VA", taskA.GetAwaiter().GetResult());
        Assert.Equal("B:TB:VB", taskB.GetAwaiter().GetResult());
        Assert.Equal(4, pending.Count);
        Assert.NotSame(engine.GetHostContinuationIdentity(taskA), engine.GetHostContinuationIdentity(taskB));
        Assert.Null(engine.Advanced.CurrentInvocationScope);
        Assert.Null(engine.HostContinuationFailure);
    });

    [Theory]
    [InlineData("task", "ok")]
    [InlineData("valueTask", "ok")]
    [InlineData("voidTask", "undefined")]
    [InlineData("voidValueTask", "undefined")]
    public Task ScopedMethodAndDelegateContinuationsStillReturnClrData(string kind, string expected) => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine();
        using var scheduler = new Scheduler();
        var service = new Service();
        engine.SetValue("load", DelegateFor(service, kind));
        engine.SetValue("api", service);
        var method = kind switch { "task" => "LoadTask", "valueTask" => "LoadValueTask", "voidTask" => "NotifyTask", _ => "NotifyValueTask" };
        var scope = engine.Advanced.CreateScope();
        engine.Execute("function run() { return [String(load()), String(api." + method + "())].join(':'); }", scope);
        var task = engine.InvokeWithHostContinuationsAsync(engine.GetValue("run", scope), JsValue.Undefined, [], scope, scheduler,
            (e, value) => { Assert.Same(scope, e.Advanced.CurrentInvocationScope); return value.AsString(); });
        scheduler.PumpUntil(() => task.IsCompleted);
        Assert.Equal(expected + ":" + expected, task.GetAwaiter().GetResult());
        Assert.Equal(2, service.Calls);
    });

    private static Delegate DelegateFor(Service service, string kind) => kind switch
    {
        "task" => new Func<Task<string>>(service.LoadTask),
        "valueTask" => new Func<ValueTask<string>>(service.LoadValueTask),
        "voidTask" => new Func<Task>(service.NotifyTask),
        _ => new Func<ValueTask>(service.NotifyValueTask)
    };

    public sealed class Service
    {
        public int Calls { get; private set; }
        public Task<string> LoadTask() { Calls++; return Task.FromResult("ok"); }
        public ValueTask<string> LoadValueTask() { Calls++; return ValueTask.FromResult("ok"); }
        public Task NotifyTask() { Calls++; return Task.CompletedTask; }
        public ValueTask NotifyValueTask() { Calls++; return ValueTask.CompletedTask; }
    }

    private sealed class TaskConverter : IObjectConverter
    {
        internal int Calls;
        public bool TryConvert(Engine engine, object value, [NotNullWhen(true)] out JsValue? result)
        {
            if (value is Task)
            {
                Calls++;
                result = JsString.Create("converted");
                return true;
            }
            result = null;
            return false;
        }
    }

    private sealed class Scheduler : IHostContinuationScheduler, IDisposable
    {
        private readonly int _owner = Environment.CurrentManagedThreadId;
        private readonly ConcurrentQueue<Action> _queue = new();
        private readonly AutoResetEvent _posted = new(false);
        public bool CheckAccess() => Environment.CurrentManagedThreadId == _owner;
        public void Post(Action callback) { _queue.Enqueue(callback); _posted.Set(); }
        public void PumpUntil(Func<bool> done)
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
