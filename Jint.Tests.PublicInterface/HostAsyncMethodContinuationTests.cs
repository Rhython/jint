// task 结果只在 owner 调度器已完成恢复之后读取。
#pragma warning disable xUnit1031

using System.Collections.Concurrent;
using Jint.Runtime;
using Jint.Runtime.Continuations;

namespace Jint.Tests.PublicInterface;

public sealed class HostAsyncMethodContinuationTests
{
    [Theory]
    [InlineData("LoadAsync", "loaded:request")]
    [InlineData("LoadValueAsync", "loaded:request")]
    [InlineData("NotifyAsync", "undefined")]
    [InlineData("NotifyValueAsync", "undefined")]
    public void SetValueExposesAsyncInstanceMethodsWithoutManualWrappers(string method, string expected)
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        var service = new Service();
        engine.SetValue("api", service);
        var completion = engine.EvaluateWithHostContinuationsAsync(
            $"String(api.{method}('request'))", scheduler, static (_, value) => value.AsString());
        Assert.False(completion.IsCompleted);
        scheduler.RunUntil(() => completion.IsCompleted);
        Assert.Equal(expected, completion.GetAwaiter().GetResult());
        Assert.Equal(1, service.Calls);
        Assert.Equal(scheduler.OwnerThreadId, service.InvocationThread);
    }

    [Fact]
    public void SetValueExposesAsyncMethodsToNativeModules()
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        engine.SetValue("api", new Service());
        engine.Modules.Add("entry", "export const result = api.LoadAsync('module');");
        var completion = engine.ImportModuleWithHostContinuationsAsync(
            "entry", scheduler, static (_, value) => value.AsObject().Get("result").AsString());
        scheduler.RunUntil(() => completion.IsCompleted);
        Assert.Equal("loaded:module", completion.GetAwaiter().GetResult());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrdinaryEvaluationDoesNotImplicitlyAwaitObjectMethods(bool taskInterop)
    {
        using var engine = new Engine(options => options.ExperimentalFeatures =
            taskInterop ? ExperimentalFeature.TaskInterop : ExperimentalFeature.None);
        engine.SetValue("api", new Service());
        Assert.Equal(taskInterop, engine.Evaluate("api.LoadAsync('ordinary') instanceof Promise").AsBoolean());
    }

    [Fact]
    public void ReturnedDtoCanBeUsedByFollowingSynchronousLookingCalls()
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        var service = new Service();
        engine.SetValue("api", service);
        var completion = engine.EvaluateWithHostContinuationsAsync("""
            function workflow() {
                const resource = api.LoadResourceAsync('resource');
                return api.LoadAsync(resource.Content);
            }
            workflow();
            """, scheduler, static (_, value) => value.AsString());
        scheduler.RunUntil(() => completion.IsCompleted);
        Assert.Equal("loaded:resource:content", completion.GetAwaiter().GetResult());
        Assert.Equal(2, service.Calls);
    }

    [Fact]
    public void AsyncMethodFailureCanBeCaughtWithoutBreakingEngine()
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        engine.SetValue("api", new Service());
        var completion = engine.EvaluateWithHostContinuationsAsync("""
            var message;
            try { api.FailAsync(); } catch(e) { message = e.message; }
            message;
            """, scheduler, static (_, value) => value.AsString());
        scheduler.RunUntil(() => completion.IsCompleted);
        Assert.Contains("service failure", completion.GetAwaiter().GetResult());
        Assert.Equal(2d, engine.Evaluate("1+1").AsNumber());
    }

    public sealed record Resource(string Content);

    public sealed class Service
    {
        public int Calls { get; private set; }
        public int InvocationThread { get; private set; }
        private void Invoked() { Calls++; InvocationThread = Environment.CurrentManagedThreadId; }
        public async Task<string> LoadAsync(string id)
        {
            Invoked();
            await Task.Delay(5).ConfigureAwait(false);
            return "loaded:" + id;
        }
        public async ValueTask<string> LoadValueAsync(string id)
        {
            Invoked();
            await Task.Delay(5).ConfigureAwait(false);
            return "loaded:" + id;
        }
        public async Task NotifyAsync(string id) { Invoked(); await Task.Delay(5).ConfigureAwait(false); }
        public async ValueTask NotifyValueAsync(string id) { Invoked(); await Task.Delay(5).ConfigureAwait(false); }
        public async Task<Resource> LoadResourceAsync(string id)
        {
            Invoked();
            await Task.Delay(5).ConfigureAwait(false);
            return new Resource(id + ":content");
        }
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
