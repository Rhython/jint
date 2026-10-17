// task 结果只在 owner 调度器已完成恢复之后读取。
#pragma warning disable xUnit1031

using System.Collections.Concurrent;
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Continuations;

namespace Jint.Tests.PublicInterface;

/// <summary>
/// <c>Engine.Advanced.CreateHostAwaitableFunction</c> must be indistinguishable from a reflected CLR
/// instance method with the same declared return type. Every scenario runs once against the reflected
/// method (<c>generated: false</c>) and once against the host-bound function (<c>generated: true</c>)
/// with the same expectations.
/// </summary>
public sealed class HostAwaitableFunctionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SynchronousResultReturnsWithoutSuspending(bool generated)
    {
        var service = new Service();
        using var engine = CreateEngine(generated, service);
        using var scheduler = new OwnerScheduler();
        Assert.Equal("echo:a", engine.Evaluate("api.Echo('a')").AsString());
        var completion = engine.EvaluateWithHostContinuationsAsync(
            "api.Echo('b')", scheduler, static (_, value) => value.AsString());
        Assert.True(completion.IsCompleted);
        Assert.Equal("echo:b", completion.GetAwaiter().GetResult());
        Assert.Equal(2, service.Calls);
    }

    [Theory]
    [InlineData(false, "LoadAsync", "loaded:request")]
    [InlineData(true, "LoadAsync", "loaded:request")]
    [InlineData(false, "NotifyAsync", "undefined")]
    [InlineData(true, "NotifyAsync", "undefined")]
    [InlineData(false, "CountValueAsync", "7")]
    [InlineData(true, "CountValueAsync", "7")]
    [InlineData(false, "CompletedAsync", "done:request")]
    [InlineData(true, "CompletedAsync", "done:request")]
    public void AwaitableResultSuspendsAndResumesOnOwnerThread(bool generated, string method, string expected)
    {
        var service = new Service();
        using var engine = CreateEngine(generated, service);
        using var scheduler = new OwnerScheduler();
        var completion = engine.EvaluateWithHostContinuationsAsync(
            $"function run() {{ return String(api.{method}('request')); }} run();",
            scheduler, static (_, value) => value.AsString());
        // an already-completed Task still resumes on a later owner turn
        Assert.False(completion.IsCompleted);
        scheduler.RunUntil(() => completion.IsCompleted);
        Assert.Equal(expected, completion.GetAwaiter().GetResult());
        Assert.Equal(1, service.Calls);
        Assert.Equal(scheduler.OwnerThreadId, service.InvocationThread);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CatchableSynchronousFailureThrowsAtTheCallWithoutSuspending(bool generated)
    {
        var service = new Service();
        using var engine = CreateEngine(generated, service, static options => options.CatchClrExceptions());
        using var scheduler = new OwnerScheduler();
        var completion = engine.EvaluateWithHostContinuationsAsync("""
            var observed;
            try { api.ThrowAsync(); } catch (e) { observed = (e instanceof TypeError) + ':' + e.message; }
            observed;
            """, scheduler, static (_, value) => value.AsString());
        Assert.True(completion.IsCompleted);
        Assert.Equal("false:sync failure", completion.GetAwaiter().GetResult());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UncaughtSynchronousFailurePropagatesToTheHost(bool generated)
    {
        var service = new Service();
        using var engine = CreateEngine(generated, service);
        using var scheduler = new OwnerScheduler();
        var completion = engine.EvaluateWithHostContinuationsAsync(
            "try { api.ThrowAsync(); } catch (e) { 'caught'; }", scheduler);
        Assert.True(completion.IsCompleted);
        var exception = Assert.Throws<InvalidOperationException>(() => completion.GetAwaiter().GetResult());
        Assert.Equal("sync failure", exception.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JavaScriptErrorKeepsItsTypeAndDoesNotSuspend(bool generated)
    {
        var service = new Service();
        using var engine = CreateEngine(generated, service);
        using var scheduler = new OwnerScheduler();
        var completion = engine.EvaluateWithHostContinuationsAsync("""
            var observed;
            try { api.RejectAsync(); } catch (e) { observed = (e instanceof TypeError) + ':' + e.message; }
            observed;
            """, scheduler, static (_, value) => value.AsString());
        Assert.True(completion.IsCompleted);
        Assert.Equal("true:bad argument", completion.GetAwaiter().GetResult());
    }

    [Fact]
    public void JavaScriptErrorBypassesTheClrExceptionHandler()
    {
        var service = new Service();
        using var engine = CreateEngine(generated: true, service, static options => options.CatchClrExceptions());
        Assert.Equal("true:bad argument", engine.Evaluate("""
            try { api.RejectAsync(); } catch (e) { (e instanceof TypeError) + ':' + e.message; }
            """).AsString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AsynchronousFailureIsThrownAtTheOriginalCallAfterResume(bool generated)
    {
        var service = new Service();
        using var engine = CreateEngine(generated, service);
        using var scheduler = new OwnerScheduler();
        var completion = engine.EvaluateWithHostContinuationsAsync("""
            var message;
            try { api.FailAsync(); } catch (e) { message = e.message; }
            message;
            """, scheduler, static (_, value) => value.AsString());
        Assert.False(completion.IsCompleted);
        scheduler.RunUntil(() => completion.IsCompleted);
        Assert.Equal("service failure", completion.GetAwaiter().GetResult());
        Assert.Equal(2d, engine.Evaluate("1+1").AsNumber());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeCallbackRejectsBeforeTheBodyRuns(bool generated)
    {
        var service = new Service();
        using var engine = CreateEngine(generated, service);
        using var scheduler = new OwnerScheduler();
        var completion = engine.EvaluateWithHostContinuationsAsync("""
            var message;
            try { [1].map(() => api.LoadAsync('x')); } catch (e) { message = e.message; }
            message;
            """, scheduler, static (_, value) => value.AsString());
        Assert.True(completion.IsCompleted);
        Assert.Contains("direct synchronous host-continuation call chain", completion.GetAwaiter().GetResult());
        Assert.Equal(0, service.Calls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void OrdinaryEvaluationConvertsTheAwaitableLikeReflection(bool generated, bool taskInterop)
    {
        var service = new Service();
        using var engine = CreateEngine(generated, service, options => options.ExperimentalFeatures =
            taskInterop ? ExperimentalFeature.TaskInterop : ExperimentalFeature.None);
        Assert.Equal(taskInterop, engine.Evaluate("api.CompletedAsync('x') instanceof Promise").AsBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScopedInvocationSuspendsAndRejectsNativeCallbacks(bool generated)
    {
        var service = new Service();
        using var engine = CreateEngine(generated, service);
        using var scheduler = new OwnerScheduler();
        var parent = engine.Advanced.CreateScope();
        engine.Execute(Engine.PrepareScript("""
            function run() { return api.LoadAsync('scoped'); }
            function mapped() { try { [1].map(() => api.LoadAsync('x')); } catch (e) { return e.message; } }
            """), parent);
        var child = engine.Advanced.CreateScope(parent.GlobalObject);

        var completion = engine.InvokeWithHostContinuationsAsync(
            engine.GetValue("run", parent), JsValue.Undefined, [], child, scheduler, static (_, value) => value.AsString());
        Assert.False(completion.IsCompleted);
        scheduler.RunUntil(() => completion.IsCompleted);
        Assert.Equal("loaded:scoped", completion.GetAwaiter().GetResult());

        var rejected = engine.InvokeWithHostContinuationsAsync(
            engine.GetValue("mapped", parent), JsValue.Undefined, [], child, scheduler, static (_, value) => value.AsString());
        scheduler.RunUntil(() => rejected.IsCompleted);
        Assert.Contains("requires a direct host-continuation call with an explicit scope", rejected.GetAwaiter().GetResult());
        Assert.Equal(1, service.Calls);
    }

    private static Engine CreateEngine(bool generated, Service service, Action<Options> configure = null)
    {
        var engine = new Engine(options => configure?.Invoke(options));
        service.Engine = engine;
        if (!generated)
        {
            engine.SetValue("api", service);
            return engine;
        }

        var advanced = engine.Advanced;
        var api = new JsObject(engine);
        api.Set("Echo", advanced.CreateHostAwaitableFunction("Echo", (_, args) => service.Echo(args[0].AsString()), 1));
        api.Set("LoadAsync", advanced.CreateHostAwaitableFunction("LoadAsync", (_, args) => service.LoadAsync(args[0].AsString()), 1));
        api.Set("NotifyAsync", advanced.CreateHostAwaitableFunction("NotifyAsync", (_, args) => service.NotifyAsync(args[0].AsString()), 1));
        api.Set("CountValueAsync", advanced.CreateHostAwaitableFunction("CountValueAsync", (_, args) => service.CountValueAsync(args[0].AsString()), 1));
        api.Set("CompletedAsync", advanced.CreateHostAwaitableFunction("CompletedAsync", (_, args) => service.CompletedAsync(args[0].AsString()), 1));
        api.Set("ThrowAsync", advanced.CreateHostAwaitableFunction("ThrowAsync", (_, _) => service.ThrowAsync()));
        api.Set("RejectAsync", advanced.CreateHostAwaitableFunction("RejectAsync", (_, _) => service.RejectAsync()));
        api.Set("FailAsync", advanced.CreateHostAwaitableFunction("FailAsync", (_, _) => service.FailAsync()));
        engine.SetValue("api", api);
        return engine;
    }

    public sealed class Service
    {
        public int Calls { get; private set; }
        public int InvocationThread { get; private set; }
        internal Engine Engine { get; set; }
        private void Invoked() { Calls++; InvocationThread = Environment.CurrentManagedThreadId; }
        public string Echo(string value) { Invoked(); return "echo:" + value; }
        public async Task<string> LoadAsync(string id)
        {
            Invoked();
            await Task.Delay(5).ConfigureAwait(false);
            return "loaded:" + id;
        }
        public async Task NotifyAsync(string id) { Invoked(); await Task.Delay(5).ConfigureAwait(false); }
        public async ValueTask<int> CountValueAsync(string id)
        {
            Invoked();
            await Task.Delay(5).ConfigureAwait(false);
            return id.Length;
        }
        public Task<string> CompletedAsync(string id) { Invoked(); return Task.FromResult("done:" + id); }
        public Task<string> ThrowAsync() { Invoked(); throw new InvalidOperationException("sync failure"); }
        public Task<string> RejectAsync() { Invoked(); throw new JavaScriptException(Engine.Intrinsics.TypeError, "bad argument"); }
        public Task<string> FailAsync() { Invoked(); return Task.FromException<string>(new InvalidOperationException("service failure")); }
    }

    private sealed class OwnerScheduler : IHostContinuationScheduler, IDisposable
    {
        private readonly ConcurrentQueue<Action> _callbacks = new();
        private readonly AutoResetEvent _posted = new(false);
        public int OwnerThreadId { get; } = Environment.CurrentManagedThreadId;
        public bool CheckAccess() => Environment.CurrentManagedThreadId == OwnerThreadId;
        public void Post(Action callback) { _callbacks.Enqueue(callback); _posted.Set(); }
        public void RunUntil(Func<bool> condition)
        {
            Assert.True(CheckAccess());
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!condition())
            {
                if (DateTime.UtcNow >= deadline) throw new TimeoutException("Owner 调度超时。");
                if (_callbacks.TryDequeue(out var callback)) callback();
                else _posted.WaitOne(10);
            }
        }
        public void Dispose() => _posted.Dispose();
    }
}
