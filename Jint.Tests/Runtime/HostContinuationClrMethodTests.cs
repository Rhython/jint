#nullable enable
// 所有结果只在 owner 调度器已完成任务之后读取。
#pragma warning disable xUnit1031

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks.Sources;
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Continuations;
using Jint.Runtime.Interop;

namespace Jint.Tests.Runtime;

public sealed class HostContinuationClrMethodTests
{
    [Theory]
    [InlineData("TaskAsync", false, "x")]
    [InlineData("TaskAsync", true, "x")]
    [InlineData("ValueTaskAsync", false, "x")]
    [InlineData("ValueTaskAsync", true, "x")]
    [InlineData("TaskWithoutResultAsync", false, "undefined")]
    [InlineData("TaskWithoutResultAsync", true, "undefined")]
    [InlineData("ValueTaskWithoutResultAsync", false, "undefined")]
    [InlineData("ValueTaskWithoutResultAsync", true, "undefined")]
    public void SupportsDeclaredAwaitablesOnLaterOwnerTurn(string method, bool completed, string expected)
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine();
        var service = new Service(completed);
        engine.SetValue("api", service);
        var task = engine.EvaluateWithHostContinuationsAsync(
            $"String(api.{method}('x'))", scheduler, static (_, value) => value.AsString());
        Assert.False(task.IsCompleted);
        Assert.Equal(1, service.Calls);
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.Equal(expected, task.GetAwaiter().GetResult());
        Assert.All(service.InvocationThreads, id => Assert.Equal(scheduler.OwnerThreadId, id));
        Assert.True(scheduler.PostCount > 0);
    }

    [Fact]
    public void PreservesArgumentCalleeAndBodySideEffectsAcrossRepeatedCalls()
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine();
        var service = new Service(completed: false);
        engine.SetValue("api", service);
        var script = Engine.PrepareScript("""
            var calleeReads = 0, argumentsRead = 0;
            function callee() { calleeReads++; return api; }
            function argument(x) { argumentsRead++; return x; }
            function workflow() {
                var output = '';
                try {
                    for (let i = 0; i < 3; i++) {
                        output += callee().TaskAsync(argument(String(i)));
                    }
                    return output;
                } finally {
                    output += api.ValueTaskAsync('finally');
                }
            }
            workflow() + ':' + calleeReads + ':' + argumentsRead;
            """);
        for (var i = 0; i < 3; i++)
        {
            var task = engine.EvaluateWithHostContinuationsAsync(
                script, scheduler, static (_, value) => value.AsString());
            scheduler.RunUntil(() => task.IsCompleted);
            Assert.Equal("012:3:3", task.GetAwaiter().GetResult());
        }
        Assert.Equal(12, service.Calls);
        Assert.Equal(2, engine.Evaluate("1+1").AsInteger());
    }

    [Fact]
    public void SupportsOverloadsGenericsAndInheritedMethods()
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine();
        var service = new Service(completed: true);
        engine.SetValue("api", service);
        var task = engine.EvaluateWithHostContinuationsAsync(
            "api.OverloadAsync('a') + ':' + api.OverloadAsync(7) + ':' + api.EchoAsync(9) + ':' + api.InheritedAsync()",
            scheduler, static (_, value) => value.AsString());
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.Equal("text:a:107:9:inherited", task.GetAwaiter().GetResult());
        Assert.Equal(3, service.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrdinaryEvaluationPreservesTaskInterop(bool enabled)
    {
        using var engine = new Engine(options => options.ExperimentalFeatures = enabled ? ExperimentalFeature.TaskInterop : ExperimentalFeature.None);
        var service = new Service(completed: true);
        engine.SetValue("api", service);
        Assert.Equal(enabled, engine.Evaluate("api.TaskAsync('x') instanceof Promise").AsBoolean());
        Assert.Equal(1, service.Calls);
    }

    [Theory]
    [InlineData("api.TaskAsync.call(api, 'x')")]
    [InlineData("api.TaskAsync.apply(api, ['x'])")]
    [InlineData("api.TaskAsync.bind(api)('x')")]
    [InlineData("[1].map(() => api.TaskAsync('x'))")]
    [InlineData("({get value() { return api.TaskAsync('x'); }}).value")]
    [InlineData("api.TaskAsync(({get value() { return api.TaskAsync('x'); }}).value)")]
    [InlineData("(function*(){ api.TaskAsync('x'); })().next()")]
    public void RejectsUnsupportedBoundariesBeforeStartingOperation(string script)
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine();
        var service = new Service(completed: true);
        engine.SetValue("api", service);
        var task = engine.EvaluateWithHostContinuationsAsync(script, scheduler);
        scheduler.RunUntil(() => task.IsCompleted);
        var error = Assert.Throws<JavaScriptException>(() => task.GetAwaiter().GetResult());
        Assert.Contains("direct synchronous", error.Message);
        Assert.Equal(0, service.Calls);
        Assert.Equal(2, engine.Evaluate("1+1").AsInteger());
    }

    [Fact]
    public void RejectsAsyncFunctionBoundaryBeforeStartingOperation()
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine();
        var service = new Service(completed: true);
        engine.SetValue("api", service);
        var task = engine.EvaluateWithHostContinuationsAsync("""
            var error;
            (async function() {
                try { api.TaskAsync('x'); } catch (e) { error = e.message; }
            })();
            error;
            """, scheduler, static (_, value) => value.AsString());
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.Contains("direct synchronous", task.GetAwaiter().GetResult());
        Assert.Equal(0, service.Calls);
    }

    [Fact]
    public void SameCalleeReentryCannotInheritDirectCallQualification()
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine();
        var service = new Service(completed: true);
        engine.SetValue("api", service);
        var task = engine.EvaluateWithHostContinuationsAsync("""
            var rejected = 0;
            var result = api.ReenterAsync(() => {
                try { api.ReenterAsync(() => {}); }
                catch(e) { if (e.message.includes('direct synchronous')) rejected++; }
            });
            result + ':' + rejected;
            """, scheduler, static (_, value) => value.AsString());
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.Equal("outer:1", task.GetAwaiter().GetResult());
        Assert.Equal(1, service.Calls);
    }

    [Fact]
    public void TypedResultConvertersRunInRegistrationOrderOnOwnerThread()
    {
        using var scheduler = new OwnerScheduler();
        var first = new DtoConverter(scheduler.OwnerThreadId, converts: false);
        var second = new DtoConverter(scheduler.OwnerThreadId, converts: true);
        var third = new DtoConverter(scheduler.OwnerThreadId, converts: true);
        using var engine = new Engine(options => options
            .AddObjectConverter(first, typeof(Dto))
            .AddObjectConverter(second, typeof(Dto))
            .AddObjectConverter(third, typeof(Dto)));
        engine.SetValue("api", new Service(completed: false));
        var task = engine.EvaluateWithHostContinuationsAsync(
            "api.DtoAsync('converted')", scheduler, static (_, value) => value.AsString());
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.Equal("converted", task.GetAwaiter().GetResult());
        Assert.Equal(1, first.Calls);
        Assert.Equal(1, second.Calls);
        Assert.Equal(0, third.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AwaitableConverterKeepsOriginalPath(bool typed)
    {
        using var scheduler = new OwnerScheduler();
        var converter = new TaskConverter();
        using var engine = new Engine(options =>
        {
            if (typed) options.AddObjectConverter(converter, typeof(Task));
            else options.AddObjectConverter(converter);
        });
        var service = new Service(completed: true);
        engine.SetValue("api", service);
        var task = engine.EvaluateWithHostContinuationsAsync(
            "api.TaskAsync('x')", scheduler, static (_, value) => value.AsString());
        Assert.True(task.IsCompleted);
        Assert.Equal("task-converter", task.GetAwaiter().GetResult());
        Assert.Equal(1, converter.Calls);
        Assert.Equal(1, service.Calls);
        Assert.Equal(0, scheduler.PostCount);
    }

    [Fact]
    public void UnrestrictedConverterConservativelyPreservesPromisePath()
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine(options =>
        {
            options.ExperimentalFeatures = ExperimentalFeature.TaskInterop;
            options.AddObjectConverter(new DtoConverter(scheduler.OwnerThreadId, converts: true));
        });
        engine.SetValue("api", new Service(completed: true));
        var task = engine.EvaluateWithHostContinuationsAsync(
            "api.TaskAsync('x') instanceof Promise", scheduler, static (_, value) => value.AsBoolean());
        Assert.True(task.IsCompleted);
        Assert.True(task.GetAwaiter().GetResult());
        Assert.Equal(0, scheduler.PostCount);
    }

    [Fact]
    public void ObjectDeclaredResultsPropertiesAndDelegatesKeepTheirOriginalPath()
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine(options => options.ExperimentalFeatures = ExperimentalFeature.TaskInterop);
        engine.SetValue("api", new Service(completed: true));
        engine.SetValue("callback", new Func<Task<string>>(() => Task.FromResult("delegate")));
        var task = engine.EvaluateWithHostContinuationsAsync("""
            (api.ObjectAsync('x') instanceof Promise)
                && (api.TaskProperty instanceof Promise)
                && (callback() instanceof Promise);
            """, scheduler, static (_, value) => value.AsBoolean());
        Assert.True(task.IsCompleted);
        Assert.True(task.GetAwaiter().GetResult());
        Assert.Equal(0, scheduler.PostCount);
    }

    [Fact]
    public void StaticMethodsKeepTheirOriginalPath()
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine(options => options.ExperimentalFeatures = ExperimentalFeature.TaskInterop);
        engine.SetValue("api", TypeReference.CreateTypeReference(engine, typeof(Service)));
        var task = engine.EvaluateWithHostContinuationsAsync(
            "api.StaticAsync() instanceof Promise", scheduler, static (_, value) => value.AsBoolean());
        Assert.True(task.IsCompleted);
        Assert.True(task.GetAwaiter().GetResult());
        Assert.Equal(0, scheduler.PostCount);
    }

    [Theory]
    [InlineData("NullAsync", "null awaitable", 1)]
    [InlineData("JavaScriptValueAsync", "CLR data", 0)]
    [InlineData("ObjectJavaScriptValueAsync", "CLR data", 1)]
    public void RejectsInvalidAsyncResultsAndPreservesEngine(string method, string message, int calls)
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine();
        var service = new Service(completed: true);
        engine.SetValue("api", service);
        var task = engine.EvaluateWithHostContinuationsAsync($"api.{method}()", scheduler);
        scheduler.RunUntil(() => task.IsCompleted);
        var error = Assert.Throws<JavaScriptException>(() => task.GetAwaiter().GetResult());
        Assert.Contains(message, error.Message);
        Assert.Equal(calls, service.Calls);
        Assert.Equal(2, engine.Evaluate("1+1").AsInteger());
    }

    [Fact]
    public void AsyncFailuresCanBeCaughtAndFinallyCanSuspend()
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine();
        var service = new Service(completed: true);
        engine.SetValue("api", service);
        var task = engine.EvaluateWithHostContinuationsAsync("""
            var result = '';
            try { api.FailureAsync(); }
            catch(e) { result = e.message; }
            finally { result += ':' + api.TaskAsync('finally'); }
            result;
            """, scheduler, static (_, value) => value.AsString());
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.Contains("expected failure", task.GetAwaiter().GetResult());
        Assert.EndsWith(":finally", task.GetAwaiter().GetResult());
        Assert.Equal(2, service.Calls);
        Assert.Equal(2, engine.Evaluate("1+1").AsInteger());
    }

    [Theory]
    [InlineData("FailureAsync")]
    [InlineData("ValueTaskFailureAsync")]
    [InlineData("TaskWithoutResultFailureAsync")]
    [InlineData("ValueTaskWithoutResultFailureAsync")]
    [InlineData("CanceledAsync")]
    public void AllAwaitableFailureKindsReturnThroughTheOriginalCall(string method)
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine();
        var service = new Service(completed: true);
        engine.SetValue("api", service);
        var task = engine.EvaluateWithHostContinuationsAsync(
            $"var caught = false; try {{ api.{method}(); }} catch(e) {{ caught = true; }} caught;",
            scheduler, static (_, value) => value.AsBoolean());
        Assert.False(task.IsCompleted);
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.True(task.GetAwaiter().GetResult());
        Assert.Equal(1, service.Calls);
        Assert.Equal(2, engine.Evaluate("1+1").AsInteger());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ValueTaskSourceIsConsumedExactlyOnce(bool completed)
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine();
        var service = new SourceService();
        if (completed) service.Source.SetResult("source");
        engine.SetValue("api", service);
        var task = engine.EvaluateWithHostContinuationsAsync(
            "api.ReadAsync()", scheduler, static (_, value) => value.AsString());
        Assert.False(task.IsCompleted);
        if (!completed) service.Source.SetResult("source");
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.Equal("source", task.GetAwaiter().GetResult());
        Assert.Equal(1, service.Source.GetResultCalls);
        Assert.Equal(1, service.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellationAndDisposeIgnoreLateCompletion(bool dispose)
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine();
        using var cancellation = new CancellationTokenSource();
        var service = new PendingService();
        engine.SetValue("api", service);
        var task = engine.EvaluateWithHostContinuationsAsync(
            "api.ReadAsync(); globalThis.late = true;", scheduler,
            cancellationToken: cancellation.Token);
        Assert.False(task.IsCompleted);
        if (dispose) engine.Dispose();
        else cancellation.Cancel();
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.ThrowsAny<Exception>(() => task.GetAwaiter().GetResult());
        service.Pending.SetResult("late");
        Assert.Equal(1, service.Calls);
        if (!dispose)
        {
            Assert.Equal("undefined", engine.Evaluate("typeof late").AsString());
            Assert.Equal(2, engine.Evaluate("1+1").AsInteger());
        }
    }

    [Fact]
    public void OrdinaryModulesAndCyclesCanSuspendClrInstanceMethods()
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine();
        var service = new Service(completed: false);
        engine.SetValue("api", service);
        engine.Modules.Add("a", "import { b } from 'b'; export const a = api.TaskAsync('a') + b;");
        engine.Modules.Add("b", "import 'a'; export const b = api.ValueTaskAsync('b');");
        var task = engine.ImportModuleWithHostContinuationsAsync(
            "a", scheduler, static (_, value) => value.AsObject().Get("a").AsString());
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.Equal("ab", task.GetAwaiter().GetResult());
        Assert.Equal(2, service.Calls);
        Assert.Equal("ab", engine.Modules.Import("a").Get("a").AsString());
        Assert.Equal(2, service.Calls);
    }

    [Fact]
    public void ExtensionMethodsKeepTheirOriginalPath()
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine(options =>
        {
            options.ExperimentalFeatures = ExperimentalFeature.TaskInterop;
            options.AddExtensionMethods(typeof(HostContinuationAsyncExtensions));
        });
        engine.SetValue("api", new Service(completed: true));
        var task = engine.EvaluateWithHostContinuationsAsync(
            "api.ExtensionAsync() instanceof Promise", scheduler, static (_, value) => value.AsBoolean());
        Assert.True(task.IsCompleted);
        Assert.True(task.GetAwaiter().GetResult());
        Assert.Equal(0, scheduler.PostCount);
    }

    [Fact]
    public void PendingOperationDoesNotReceiveAnInjectedCancellationToken()
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine();
        using var cancellation = new CancellationTokenSource();
        var service = new AdditionalService();
        engine.SetValue("api", service);
        var task = engine.EvaluateWithHostContinuationsAsync(
            "api.TokenAsync()", scheduler, static (_, value) => value.AsBoolean(),
            cancellationToken: cancellation.Token);
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.False(task.GetAwaiter().GetResult());
    }

    [Fact]
    public void NullTaskResultIsNullAndNestedTaskIsNotImplicitlyAwaitedAgain()
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine(options => options.ExperimentalFeatures = ExperimentalFeature.TaskInterop);
        var service = new AdditionalService();
        engine.SetValue("api", service);
        var task = engine.EvaluateWithHostContinuationsAsync(
            "api.NullResultAsync() === null && api.NestedAsync() instanceof Promise",
            scheduler, static (_, value) => value.AsBoolean());
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.True(task.GetAwaiter().GetResult());
        Assert.False(service.Inner.Task.IsCompleted);
        service.Inner.SetResult("done");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NonGenericValueTaskSourceIsConsumedExactlyOnce(bool completed)
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine();
        var service = new VoidSourceService();
        if (completed) service.Source.Complete();
        engine.SetValue("api", service);
        var task = engine.EvaluateWithHostContinuationsAsync(
            "api.ReadAsync()", scheduler, static (_, value) => value.IsUndefined());
        Assert.False(task.IsCompleted);
        if (!completed) service.Source.Complete();
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.True(task.GetAwaiter().GetResult());
        Assert.Equal(1, service.Source.GetResultCalls);
    }

    [Fact]
    public void FailedModuleCachesAsyncClrMethodFailureAndLeavesEngineUsable()
    {
        using var scheduler = new OwnerScheduler();
        using var engine = new Engine();
        var service = new Service(completed: true);
        engine.SetValue("api", service);
        engine.Modules.Add("bad", "api.FailureAsync(); export const value = 1;");
        var task = engine.ImportModuleWithHostContinuationsAsync("bad", scheduler);
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.Contains("expected failure", Assert.Throws<JavaScriptException>(() => task.GetAwaiter().GetResult()).Message);
        Assert.Contains("expected failure", Assert.Throws<JavaScriptException>(() => engine.Modules.Import("bad")).Message);
        Assert.Equal(1, service.Calls);
        Assert.Equal(2, engine.Evaluate("1+1").AsInteger());
    }

    public sealed class AdditionalService
    {
        public TaskCompletionSource<string> Inner { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string?> NullResultAsync() => Task.FromResult<string?>(null);
        public Task<Task<string>> NestedAsync() => Task.FromResult(Inner.Task);
        public Task<bool> TokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(cancellationToken.CanBeCanceled);
    }

    public sealed class VoidSourceService
    {
        public SingleUseVoidSource Source { get; } = new();
        public ValueTask ReadAsync() => new(Source, Source.Version);
    }

    public sealed class SingleUseVoidSource : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };
        public short Version => _core.Version;
        public int GetResultCalls { get; private set; }
        public void Complete() => _core.SetResult(true);
        public void GetResult(short token) { GetResultCalls++; _core.GetResult(token); }
        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }

    public class BaseService
    {
        public Task<string> InheritedAsync() => Task.FromResult("inherited");
    }

    public sealed class Service(bool completed) : BaseService
    {
        public int Calls { get; private set; }
        public List<int> InvocationThreads { get; } = new();
        public Task<string> TaskProperty => Task.FromResult("property");
        private void Invoked()
        {
            Calls++;
            InvocationThreads.Add(Environment.CurrentManagedThreadId);
        }
        private async Task<string> CompleteAsync(string value)
        {
            if (!completed) await Task.Delay(5).ConfigureAwait(false);
            return value;
        }
        public Task<string> TaskAsync(string value) { Invoked(); return CompleteAsync(value); }
        public ValueTask<string> ValueTaskAsync(string value) { Invoked(); return new(CompleteAsync(value)); }
        public Task TaskWithoutResultAsync(string value) { Invoked(); return CompleteAsync(value); }
        public ValueTask ValueTaskWithoutResultAsync(string value) { Invoked(); return new(CompleteAsync(value)); }
        public Task<string> OverloadAsync(string value) { Invoked(); return Task.FromResult("text:" + value); }
        public Task<int> OverloadAsync(int value) { Invoked(); return Task.FromResult(100 + value); }
        public Task<T> EchoAsync<T>(T value) { Invoked(); return Task.FromResult(value); }
        public Task<string> ReenterAsync(Action callback) { Invoked(); callback(); return Task.FromResult("outer"); }
        public async Task<Dto> DtoAsync(string value) { Invoked(); await Task.Delay(5).ConfigureAwait(false); return new(value); }
        public object ObjectAsync(string value) { Invoked(); return Task.FromResult(value); }
        public static Task<string> StaticAsync() => Task.FromResult("static");
        public Task<string> NullAsync() { Invoked(); return null!; }
        public Task<JsValue> JavaScriptValueAsync() { Invoked(); return Task.FromResult<JsValue>(new JsString("invalid")); }
        public Task<object> ObjectJavaScriptValueAsync() { Invoked(); return Task.FromResult<object>(new JsString("invalid")); }
        public Task<string> FailureAsync() { Invoked(); return Task.FromException<string>(new InvalidOperationException("expected failure")); }
        public ValueTask<string> ValueTaskFailureAsync() { Invoked(); return new(Task.FromException<string>(new InvalidOperationException("expected failure"))); }
        public Task TaskWithoutResultFailureAsync() { Invoked(); return Task.FromException(new InvalidOperationException("expected failure")); }
        public ValueTask ValueTaskWithoutResultFailureAsync() { Invoked(); return new(Task.FromException(new InvalidOperationException("expected failure"))); }
        public Task<string> CanceledAsync() { Invoked(); return Task.FromCanceled<string>(new CancellationToken(canceled: true)); }
    }

    public sealed record Dto(string Value);

    private sealed class DtoConverter(int ownerThreadId, bool converts) : IObjectConverter
    {
        public int Calls { get; private set; }
        public bool TryConvert(Engine engine, object value, [NotNullWhen(true)] out JsValue? result)
        {
            result = null;
            if (value is not Dto dto) return false;
            Assert.Equal(ownerThreadId, Environment.CurrentManagedThreadId);
            Calls++;
            if (!converts) return false;
            result = new JsString(dto.Value);
            return true;
        }
    }

    private sealed class TaskConverter : IObjectConverter
    {
        public int Calls { get; private set; }
        public bool TryConvert(Engine engine, object value, [NotNullWhen(true)] out JsValue? result)
        {
            result = null;
            if (value is not Task) return false;
            Calls++;
            result = new JsString("task-converter");
            return true;
        }
    }

    public sealed class SourceService
    {
        public SingleUseSource Source { get; } = new();
        public int Calls { get; private set; }
        public ValueTask<string> ReadAsync() { Calls++; return new(Source, Source.Version); }
    }

    public sealed class SingleUseSource : IValueTaskSource<string>
    {
        private ManualResetValueTaskSourceCore<string> _core = new() { RunContinuationsAsynchronously = true };
        public short Version => _core.Version;
        public int GetResultCalls { get; private set; }
        public void SetResult(string value) => _core.SetResult(value);
        public string GetResult(short token) { GetResultCalls++; return _core.GetResult(token); }
        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }

    public sealed class PendingService
    {
        public TaskCompletionSource<string> Pending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }
        public Task<string> ReadAsync() { Calls++; return Pending.Task; }
    }

    private sealed class OwnerScheduler : IHostContinuationScheduler, IDisposable
    {
        private readonly ConcurrentQueue<Action> _callbacks = new();
        private readonly AutoResetEvent _posted = new(false);
        public int OwnerThreadId { get; } = Environment.CurrentManagedThreadId;
        public int PostCount { get; private set; }
        public bool CheckAccess() => Environment.CurrentManagedThreadId == OwnerThreadId;
        public void Post(Action callback) { _callbacks.Enqueue(callback); PostCount++; _posted.Set(); }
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

public static class HostContinuationAsyncExtensions
{
    public static Task<string> ExtensionAsync(this HostContinuationClrMethodTests.Service service) => Task.FromResult("extension");
}
