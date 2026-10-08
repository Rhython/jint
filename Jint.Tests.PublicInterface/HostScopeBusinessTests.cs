#nullable enable
#pragma warning disable xUnit1031
using System.Collections.Concurrent;
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Continuations;

namespace Jint.Tests.PublicInterface;

public sealed class HostScopeBusinessTests
{
    [Fact]
    public void FiveThousandEntriesInitializeOnceAndOneFunctionServesOneHundredCalls()
    {
        using var engine = new Engine();
        var parent = engine.Advanced.CreateScope();
        engine.Execute(Engine.PrepareScript("""
            var initializationCount = 0;
            initializationCount++;
            var x = 10;
            var config = { hits: 0 };
            var catalog = Object.create(null);
            function makeEntry(index) {
                const captured = index;
                return function () {
                    x++;
                    config.hits++;
                    return captured + ':' + runId + ':' + x + ':' + config.hits;
                };
            }
            for (let i = 0; i < 5000; i++) catalog[i] = makeEntry(i);
            """), parent);
        var catalog = engine.GetValue("catalog", parent).AsObject();
        var config = engine.GetValue("config", parent).AsObject();
        var entry = catalog.Get("4999");
        Assert.Equal(5000, catalog.GetOwnPropertyKeys(Types.String).Count);
        engine.Advanced.SealObject(catalog);
        engine.Advanced.SealObject(parent.GlobalObject);
        var a = engine.Advanced.CreateScope(parent.GlobalObject);
        var b = engine.Advanced.CreateScope(parent.GlobalObject);
        engine.SetValue("runId", "A", a);
        engine.SetValue("runId", "B", b);

        for (var i = 0; i < 100; i++)
        {
            var scope = i % 2 == 0 ? a : b;
            var input = i % 2 == 0 ? "A" : "B";
            var value = engine.Call(entry, scope, JsValue.Undefined, []).AsString();
            Assert.Equal($"4999:{input}:{11 + i / 2}:{i + 1}", value);
            Assert.Same(entry, catalog.Get("4999"));
            Assert.Null(engine.Advanced.CurrentInvocationScope);
        }

        Assert.Equal(1, engine.GetValue("initializationCount", parent).AsNumber());
        Assert.Equal(10, engine.GetValue("x", parent).AsNumber());
        Assert.Equal(60, engine.GetValue("x", a).AsNumber());
        Assert.Equal(60, engine.GetValue("x", b).AsNumber());
        Assert.Same(config, engine.GetValue("config", a));
        Assert.Same(config, engine.GetValue("config", b));
        Assert.Equal(100, config.Get("hits").AsNumber());
    }

    [Fact]
    public Task OneFunctionKeepsOneHundredTwentyEightPendingScopesAndRunIdentitiesSeparate()
        => DedicatedThread.RunAsync(() =>
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        var parent = engine.Advanced.CreateScope();
        var pending = new Dictionary<string, TaskCompletionSource<int>>();
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction<string, int>(
            "wait", static (_, arguments) => arguments[0].AsString(),
            (name, _) =>
            {
                var source = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                pending.Add(name, source);
                return new ValueTask<int>(source.Task);
            }, static (_, result) => result), parent);
        engine.Execute(Engine.PrepareScript("""
            var x = 10;
            function run() {
                x += wait(runId);
                return runId + ':' + x;
            }
            """), parent);
        var entry = engine.GetValue("run", parent);
        engine.Advanced.SealObject(parent.GlobalObject);
        var tasks = new Task<string>[128];
        var scopes = new JsScope[128];
        var taskIdentities = new HostContinuationIdentity[128];
        var identities = new HashSet<HostContinuationIdentity>();
        for (var i = 0; i < tasks.Length; i++)
        {
            var name = "run-" + i;
            var scope = engine.Advanced.CreateScope(parent.GlobalObject);
            scope.HostState = name;
            engine.SetValue("runId", name, scope);
            scopes[i] = scope;
            tasks[i] = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], scope, scheduler,
                static (e, value) =>
                {
                    var text = value.AsString();
                    Assert.StartsWith((string) e.Advanced.CurrentInvocationScope!.HostState! + ':', text);
                    return text;
                });
            Assert.False(tasks[i].IsCompleted);
            var identity = engine.GetHostContinuationIdentity(tasks[i]);
            Assert.NotNull(identity);
            taskIdentities[i] = identity;
            Assert.True(identities.Add(identity));
            Assert.Null(engine.Advanced.CurrentInvocationScope);
        }
        Assert.Equal(128, pending.Count);
        for (var i = tasks.Length - 1; i >= 0; i--)
        {
            pending["run-" + i].SetResult(i);
            scheduler.RunUntil(() => tasks[i].IsCompleted);
            Assert.Equal($"run-{i}:{10 + i}", tasks[i].GetAwaiter().GetResult());
            Assert.Same(taskIdentities[i], engine.GetHostContinuationIdentity(tasks[i]));
        }
        for (var i = 0; i < scopes.Length; i++)
            Assert.Equal(10 + i, engine.GetValue("x", scopes[i]).AsNumber());
        Assert.Equal(10, engine.GetValue("x", parent).AsNumber());
        Assert.Same(entry, engine.GetValue("run", parent));
        Assert.Null(engine.Advanced.CurrentInvocationScope);
        Assert.Null(engine.CurrentHostContinuationIdentity);
    });

    private sealed class OwnerScheduler : IHostContinuationScheduler, IDisposable
    {
        private readonly ConcurrentQueue<Action> _queue = new();
        private readonly AutoResetEvent _posted = new(false);
        private readonly int _owner = Environment.CurrentManagedThreadId;

        public bool CheckAccess() => Environment.CurrentManagedThreadId == _owner;

        public void Post(Action callback)
        {
            _queue.Enqueue(callback);
            _posted.Set();
        }

        internal void RunUntil(Func<bool> completed)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!completed())
            {
                if (_queue.TryDequeue(out var callback)) callback();
                else if (DateTime.UtcNow >= deadline) throw new TimeoutException("The scoped run did not complete.");
                else _posted.WaitOne(10);
            }
        }

        public void Dispose() => _posted.Dispose();
    }
}
