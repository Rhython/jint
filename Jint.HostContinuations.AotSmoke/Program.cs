using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Jint;
using Jint.Native;
using Jint.Runtime.Continuations;

try
{
    using var scheduler = new OwnerThreadScheduler();
    using var engine = new Engine();
    var ownerThreadId = Environment.CurrentManagedThreadId;
    var snapshotThreads = new List<int>();
    var operationCompletionThreads = new ConcurrentBag<int>();
    var converterThreads = new List<int>();
    var completionConverterThread = 0;

    engine.SetValue("askInput", engine.Advanced.CreateHostContinuationFunction<string, string>(
        "askInput",
        (_, arguments) =>
        {
            snapshotThreads.Add(Environment.CurrentManagedThreadId);
            return arguments[0].AsString();
        },
        async (prompt, cancellationToken) =>
        {
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            operationCompletionThreads.Add(Environment.CurrentManagedThreadId);
            return prompt == "which one you want to load" ? "resource-1" : "unexpected";
        },
        (_, result) =>
        {
            converterThreads.Add(Environment.CurrentManagedThreadId);
            return new JsString(result);
        }));

    engine.SetValue("loadResource", engine.Advanced.CreateHostContinuationFunction<string, ResourceDto>(
        "loadResource",
        (_, arguments) =>
        {
            snapshotThreads.Add(Environment.CurrentManagedThreadId);
            return arguments[0].AsString();
        },
        async (id, cancellationToken) =>
        {
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            operationCompletionThreads.Add(Environment.CurrentManagedThreadId);
            return new ResourceDto(id, "payload");
        },
        (e, result) =>
        {
            converterThreads.Add(Environment.CurrentManagedThreadId);
            var resource = e.Intrinsics.Object.Construct(Array.Empty<JsValue>());
            resource.Set("id", result.Id);
            resource.Set("content", result.Content);
            return resource;
        }));

    engine.SetValue("send", engine.Advanced.CreateHostContinuationFunction<string, string>(
        "send",
        (_, arguments) =>
        {
            snapshotThreads.Add(Environment.CurrentManagedThreadId);
            return arguments[0].AsString();
        },
        async (content, cancellationToken) =>
        {
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            operationCompletionThreads.Add(Environment.CurrentManagedThreadId);
            return "sent:" + content;
        },
        (_, result) =>
        {
            converterThreads.Add(Environment.CurrentManagedThreadId);
            return new JsString(result);
        }));

    engine.Execute("globalThis.user = { askInput, send }; globalThis.api = { loadResource };");

    var completion = engine.EvaluateWithHostContinuationsAsync(
        """
        let answer = user.askInput("which one you want to load");
        let resource = api.loadResource(answer);
        let data = user.send(resource.content);
        data;
        """,
        scheduler,
        (_, value) =>
        {
            completionConverterThread = Environment.CurrentManagedThreadId;
            return value.AsString();
        });

    if (completion.IsCompleted)
    {
        throw new InvalidOperationException("The script should have yielded to the owner event loop.");
    }

    scheduler.RunUntil(() => completion.IsCompleted, TimeSpan.FromSeconds(10));
    var result = completion.GetAwaiter().GetResult();

    if (result != "sent:payload")
    {
        throw new InvalidOperationException($"Unexpected result: {result}");
    }

    if (snapshotThreads.Count != 3 || snapshotThreads.Any(id => id != ownerThreadId))
    {
        throw new InvalidOperationException("A request snapshot read JavaScript data outside the owner thread.");
    }

    if (converterThreads.Count != 3 || converterThreads.Any(id => id != ownerThreadId))
    {
        throw new InvalidOperationException("A host result converter ran outside the owner thread.");
    }

    if (completionConverterThread != ownerThreadId)
    {
        throw new InvalidOperationException("The final result converter ran outside the owner thread.");
    }

    if (scheduler.CallbackThreads.Any(id => id != ownerThreadId))
    {
        throw new InvalidOperationException("A JavaScript resume callback ran outside the owner thread.");
    }

    if (operationCompletionThreads.IsEmpty)
    {
        throw new InvalidOperationException("No asynchronous CLR operation completed.");
    }

    Console.WriteLine("HOST_CONTINUATION_AOT_OK:" + result);

    // 实参全为常量时直接交出调用点缓存的数组；它若不是真正的 JsValue[]，下面的枚举会使原生进程退出。
    engine.SetValue("join", new Jint.Runtime.Interop.ClrFunction(engine, "join",
        static (_, arguments) => string.Join(",", arguments.Select(static x => x.ToString()))));
    var constantArguments = engine.Evaluate("join() + '|' + join(1, 'x')").AsString();
    if (constantArguments != "|1,x")
    {
        throw new InvalidOperationException($"Unexpected constant arguments: {constantArguments}");
    }
    Console.WriteLine("CONSTANT_ARGUMENTS_AOT_OK:" + constantArguments);

    var automaticService = CreateAutomaticService(ownerThreadId);
    engine.SetValue("automatic", automaticService);
    var automaticCompletion = engine.EvaluateWithHostContinuationsAsync(
        """
        const taskResult = automatic.LoadTaskAsync('task');
        const valueTaskResult = automatic.LoadValueTaskAsync('value-task');
        const taskWithoutResult = automatic.NotifyAsync();
        const valueTaskWithoutResult = automatic.NotifyValueAsync();
        taskResult + ':' + valueTaskResult + ':' + taskWithoutResult + ':' + valueTaskWithoutResult;
        """,
        scheduler,
        static (_, value) => value.AsString());
    scheduler.RunUntil(() => automaticCompletion.IsCompleted, TimeSpan.FromSeconds(10));
    var automaticResult = automaticCompletion.GetAwaiter().GetResult();
    if (automaticResult != "task:value-task:undefined:undefined" || automaticService.Calls != 4)
    {
        throw new InvalidOperationException("普通 CLR 异步方法的 NativeAOT smoke 结果不正确。");
    }
    if (scheduler.CallbackThreads.Any(id => id != ownerThreadId))
    {
        throw new InvalidOperationException("普通 CLR 异步方法未在 owner 线程恢复。");
    }
    Console.WriteLine("HOST_CONTINUATION_CLR_METHOD_AOT_OK:" + automaticResult);

    using var shared = new Engine();
    var pending = new Dictionary<string, TaskCompletionSource<int>>();
    var identities = new Dictionary<string, HostContinuationIdentity>();
    shared.SetValue("wait", shared.Advanced.CreateHostContinuationFunction<string, int>(
        "wait", static (_, arguments) => arguments[0].AsString(),
        (name, _) =>
        {
            var source = new TaskCompletionSource<int>();
            pending.Add(name, source);
            identities.Add(name, shared.CurrentHostContinuationIdentity!);
            return new ValueTask<int>(source.Task);
        }, static (_, value) => value));
    shared.Modules.Add("catalog", """
        const math = Math;
        const trim = String.prototype.trim;
        let fixed = 7;
        let text = 'a'; text += 'b';
        export function run(ctx) { let local = ctx; return local + ':' + (math.max(0, fixed) + wait(ctx)); }
        export function write() { text = text + '!'; }
        export function read() { return text; }
        """);
    shared.Modules.Add("unsupported", "const hidden = new Proxy({}, {}); export function run() { return hidden; }");
    var catalog = shared.Modules.Import("catalog");
    shared.Modules.Import("unsupported");
    var entry = catalog.Get("run");
    var write = catalog.Get("write");
    var read = catalog.Get("read");
    var first = shared.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, ["a"], scheduler,
        static (_, value) => value.AsString());
    var second = shared.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, ["b"], scheduler,
        static (_, value) => value.AsString());
    pending["b"].SetResult(20);
    scheduler.RunUntil(() => second.IsCompleted, TimeSpan.FromSeconds(10));
    pending["a"].SetResult(10);
    scheduler.RunUntil(() => first.IsCompleted, TimeSpan.FromSeconds(10));
    if (first.GetAwaiter().GetResult() != "a:17" || second.GetAwaiter().GetResult() != "b:27"
        || ReferenceEquals(identities["a"], identities["b"]) || shared.CurrentHostContinuationIdentity is not null)
    {
        throw new InvalidOperationException("Shared function runs lost their isolated state or identity.");
    }
    Console.WriteLine("SHARED_SCRIPT_RUNTIME_AOT_OK:a:17:b:27");
    if (!ReferenceEquals(shared.GetHostContinuationIdentity(first), identities["a"]))
        throw new InvalidOperationException("Task identity does not identify its run.");

    RunScopedSmoke(engine, scheduler, ownerThreadId, automaticService);
    RunScopedDelegateSmoke(engine, scheduler, ownerThreadId);
    RunHostAwaitableFunctionSmoke(engine, scheduler);
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine("HOST_CONTINUATION_AOT_FAILED:" + exception);
    return 1;
}

// 反射式对象绑定要求宿主保留暴露的方法；awaitable 提取成员由运行时保留。
[DynamicDependency(DynamicallyAccessedMemberTypes.PublicMethods, typeof(AutomaticService))]
static AutomaticService CreateAutomaticService(int ownerThreadId) => new(ownerThreadId);

static void RunScopedSmoke(Engine engine, OwnerThreadScheduler scheduler, int ownerThreadId, AutomaticService service)
{
    var automaticCallsBefore = service.Calls;
    var realmGlobal = engine.Global;
    var parent = engine.Advanced.CreateScope();
    var pending = new Dictionary<string, TaskCompletionSource<int>>();
    var identities = new Dictionary<string, HostContinuationIdentity>();
    var conversions = new List<string>();
    engine.SetValue("scopedWait", engine.Advanced.CreateHostContinuationFunction<string, int>(
        "scopedWait",
        (_, arguments) =>
        {
            var scope = engine.Advanced.CurrentInvocationScope
                ?? throw new InvalidOperationException("The request converter lost its scope.");
            var key = arguments[0].AsString();
            if (Environment.CurrentManagedThreadId != ownerThreadId
                || !key.StartsWith((string) scope.HostState!, StringComparison.Ordinal))
                throw new InvalidOperationException("The request converter observed another run.");
            identities.Add(key, engine.CurrentHostContinuationIdentity!);
            return key;
        },
        (key, _) =>
        {
            var source = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.Add(key, source);
            return new ValueTask<int>(source.Task);
        },
        (e, value) =>
        {
            if (Environment.CurrentManagedThreadId != ownerThreadId)
                throw new InvalidOperationException("The result converter ran outside the owner thread.");
            conversions.Add((string) e.Advanced.CurrentInvocationScope!.HostState!);
            return value;
        }), parent);
    engine.Execute(Engine.PrepareScript("""
        var x = 10;
        let captured = 7;
        function scopedRun() {
            x += scopedWait(runId + ':1');
            x += scopedWait(runId + ':2');
            return runId + ':' + x + ':' + captured + ':'
                + automatic.LoadTaskAsync('task') + ':'
                + automatic.LoadValueTaskAsync('value-task');
        }
        """), parent);
    var entry = engine.GetValue("scopedRun", parent);
    engine.Advanced.SealObject(parent.GlobalObject);
    var a = engine.Advanced.CreateScope(parent.GlobalObject);
    var b = engine.Advanced.CreateScope(parent.GlobalObject);
    a.HostState = "a";
    b.HostState = "b";
    engine.SetValue("runId", "a", a);
    engine.SetValue("runId", "b", b);
    engine.SetValue("parent", parent.GlobalObject, a);
    if (engine.Evaluate("try { parent.x = 99; 'miss'; } catch (e) { 'blocked'; }", a).AsString() != "blocked")
        throw new InvalidOperationException("The sealed parent accepted a direct write.");

    string Convert(Engine e, JsValue value)
    {
        var scope = e.Advanced.CurrentInvocationScope
            ?? throw new InvalidOperationException("The final converter lost its scope.");
        var text = value.AsString();
        if (Environment.CurrentManagedThreadId != ownerThreadId
            || !text.StartsWith((string) scope.HostState! + ':', StringComparison.Ordinal))
            throw new InvalidOperationException("The final converter observed another run.");
        return text;
    }

    var first = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], a, scheduler, Convert);
    var second = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], b, scheduler, Convert);
    var firstIdentity = engine.GetHostContinuationIdentity(first);
    var secondIdentity = engine.GetHostContinuationIdentity(second);
    if (first.IsCompleted || second.IsCompleted || firstIdentity is null || secondIdentity is null
        || ReferenceEquals(firstIdentity, secondIdentity)
        || engine.Advanced.CurrentInvocationScope is not null)
        throw new InvalidOperationException("Scoped runs did not suspend independently.");
    pending["b:1"].SetResult(20);
    scheduler.RunUntil(() => pending.ContainsKey("b:2"), TimeSpan.FromSeconds(10));
    pending["a:1"].SetResult(1);
    scheduler.RunUntil(() => pending.ContainsKey("a:2"), TimeSpan.FromSeconds(10));
    pending["b:2"].SetResult(30);
    scheduler.RunUntil(() => second.IsCompleted, TimeSpan.FromSeconds(10));
    pending["a:2"].SetResult(2);
    scheduler.RunUntil(() => first.IsCompleted, TimeSpan.FromSeconds(10));

    if (first.GetAwaiter().GetResult() != "a:13:7:task:value-task"
        || second.GetAwaiter().GetResult() != "b:60:7:task:value-task"
        || conversions.Count != 4
        || conversions[0] != "b" || conversions[1] != "a"
        || conversions[2] != "b" || conversions[3] != "a"
        || !ReferenceEquals(firstIdentity, identities["a:1"])
        || !ReferenceEquals(firstIdentity, identities["a:2"])
        || !ReferenceEquals(secondIdentity, identities["b:1"])
        || !ReferenceEquals(secondIdentity, identities["b:2"])
        || !ReferenceEquals(firstIdentity, engine.GetHostContinuationIdentity(first))
        || !ReferenceEquals(secondIdentity, engine.GetHostContinuationIdentity(second))
        || engine.GetValue("x", parent).AsNumber() != 10
        || !ReferenceEquals(entry, engine.GetValue("scopedRun", parent))
        || !ReferenceEquals(realmGlobal, engine.Global)
        || engine.Advanced.CurrentInvocationScope is not null
        || engine.CurrentHostContinuationIdentity is not null
        || service.Calls != automaticCallsBefore + 4)
        throw new InvalidOperationException("Scoped native runs lost scope, identity, closure or overlay isolation.");
    Console.WriteLine("DYNAMIC_SCOPE_AOT_OK:a:13:7:task:value-task:b:60:7:task:value-task");
}

static void RunScopedDelegateSmoke(Engine engine, OwnerThreadScheduler scheduler, int ownerThreadId)
{
    var taskSources = new Dictionary<string, TaskCompletionSource<string>>();
    var valueTaskSources = new Dictionary<string, TaskCompletionSource<string>>();
    var identities = new Dictionary<string, HostContinuationIdentity>();
    Task<string> Begin(string input, string kind, Dictionary<string, TaskCompletionSource<string>> sources)
    {
        if (Environment.CurrentManagedThreadId != ownerThreadId
            || !Equals(engine.Advanced.CurrentInvocationScope?.HostState, input))
            throw new InvalidOperationException("An awaitable delegate started outside its owner scope.");
        identities.Add(input + ':' + kind, engine.CurrentHostContinuationIdentity!);
        var source = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        sources.Add(input, source);
        return source.Task;
    }
    Delegate taskDelegate = (Func<string, Task<string>>) (input => Begin(input, "task", taskSources));
    Delegate valueTaskDelegate = (Func<string, ValueTask<string>>)
        (input => new ValueTask<string>(Begin(input, "value", valueTaskSources)));
    engine.SetValue("taskDelegate", taskDelegate);
    engine.SetValue("valueTaskDelegate", valueTaskDelegate);
    var parent = engine.Advanced.CreateScope();
    engine.Execute(Engine.PrepareScript("""
        function nestedTask() { return taskDelegate(runId); }
        function nestedValueTask() { return valueTaskDelegate(runId); }
        function delegateRun() {
            let task = nestedTask();
            let value = nestedValueTask();
            return runId + ':' + task + ':' + value;
        }
        """), parent);
    var entry = engine.GetValue("delegateRun", parent);
    engine.Advanced.SealObject(parent.GlobalObject);
    var a = engine.Advanced.CreateScope(parent.GlobalObject);
    var b = engine.Advanced.CreateScope(parent.GlobalObject);
    a.HostState = "a";
    b.HostState = "b";
    engine.SetValue("runId", "a", a);
    engine.SetValue("runId", "b", b);
    string Convert(Engine e, JsValue value)
    {
        var result = value.AsString();
        if (Environment.CurrentManagedThreadId != ownerThreadId
            || !result.StartsWith((string) e.Advanced.CurrentInvocationScope!.HostState! + ':', StringComparison.Ordinal))
            throw new InvalidOperationException("An awaitable delegate completion lost its owner scope.");
        return result;
    }
    var first = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], a, scheduler, Convert);
    var second = engine.InvokeWithHostContinuationsAsync(entry, JsValue.Undefined, [], b, scheduler, Convert);
    var firstIdentity = engine.GetHostContinuationIdentity(first);
    var secondIdentity = engine.GetHostContinuationIdentity(second);
    if (first.IsCompleted || second.IsCompleted || firstIdentity is null || secondIdentity is null
        || ReferenceEquals(firstIdentity, secondIdentity) || engine.Advanced.CurrentInvocationScope is not null)
        throw new InvalidOperationException("Awaitable delegate runs did not suspend independently.");
    taskSources["b"].SetResult("task-b");
    scheduler.RunUntil(() => valueTaskSources.ContainsKey("b"), TimeSpan.FromSeconds(10));
    taskSources["a"].SetResult("task-a");
    scheduler.RunUntil(() => valueTaskSources.ContainsKey("a"), TimeSpan.FromSeconds(10));
    valueTaskSources["b"].SetResult("value-b");
    scheduler.RunUntil(() => second.IsCompleted, TimeSpan.FromSeconds(10));
    valueTaskSources["a"].SetResult("value-a");
    scheduler.RunUntil(() => first.IsCompleted, TimeSpan.FromSeconds(10));
    if (first.GetAwaiter().GetResult() != "a:task-a:value-a"
        || second.GetAwaiter().GetResult() != "b:task-b:value-b"
        || taskSources.Count != 2 || valueTaskSources.Count != 2
        || !ReferenceEquals(firstIdentity, identities["a:task"])
        || !ReferenceEquals(firstIdentity, identities["a:value"])
        || !ReferenceEquals(secondIdentity, identities["b:task"])
        || !ReferenceEquals(secondIdentity, identities["b:value"])
        || !ReferenceEquals(firstIdentity, engine.GetHostContinuationIdentity(first))
        || !ReferenceEquals(secondIdentity, engine.GetHostContinuationIdentity(second))
        || !ReferenceEquals(entry, engine.GetValue("delegateRun", parent))
        || engine.Advanced.CurrentInvocationScope is not null || engine.CurrentHostContinuationIdentity is not null)
        throw new InvalidOperationException("Awaitable delegate runs lost their identity, progress or scope.");
    Console.WriteLine("DYNAMIC_SCOPE_DELEGATE_AOT_OK:a:task-a:value-a:b:task-b:value-b");

    // Value-type instantiations also exercise the runtime-owned extraction roots, without
    // a host DynamicDependency on Task<int> or ValueTask<int>.
    engine.SetValue("numericTask", (Delegate) new Func<Task<int>>(() => Task.FromResult(41)));
    engine.SetValue("numericValueTask", (Delegate) new Func<ValueTask<int>>(() => ValueTask.FromResult(42)));
    var numericScope = engine.Advanced.CreateScope();
    engine.Execute("function numericRun() { return numericTask() + ':' + numericValueTask(); }", numericScope);
    var numeric = engine.InvokeWithHostContinuationsAsync(engine.GetValue("numericRun", numericScope),
        JsValue.Undefined, [], numericScope, scheduler, static (_, value) => value.AsString());
    scheduler.RunUntil(() => numeric.IsCompleted, TimeSpan.FromSeconds(10));
    if (numeric.GetAwaiter().GetResult() != "41:42")
        throw new InvalidOperationException("Value-type awaitable extraction failed without host preservation.");
    Console.WriteLine("DYNAMIC_SCOPE_AWAITABLE_METADATA_AOT_OK:41:42");
}

// 宿主自行绑定参数的可等待函数：不经反射解析服务方法，按声明返回类型走同一 awaitable 适配器。
static void RunHostAwaitableFunctionSmoke(Engine engine, OwnerThreadScheduler scheduler)
{
    var advanced = engine.Advanced;
    engine.SetValue("boundTask", advanced.CreateHostAwaitableFunction(
        "boundTask", static (_, arguments) => Task.FromResult((int) arguments[0].AsNumber() + 1), 1));
    engine.SetValue("boundValueTask", advanced.CreateHostAwaitableFunction(
        "boundValueTask", static (_, arguments) => ValueTask.FromResult(arguments[0].AsString()), 1));
    var scope = engine.Advanced.CreateScope();
    engine.Execute("function boundRun() { return boundTask(42) + ':' + boundValueTask('value'); }", scope);
    var completion = engine.InvokeWithHostContinuationsAsync(engine.GetValue("boundRun", scope),
        JsValue.Undefined, [], scope, scheduler, static (_, value) => value.AsString());
    scheduler.RunUntil(() => completion.IsCompleted, TimeSpan.FromSeconds(10));
    if (completion.GetAwaiter().GetResult() != "43:value")
        throw new InvalidOperationException("Host awaitable function smoke result is incorrect.");
    Console.WriteLine("HOST_AWAITABLE_FUNCTION_AOT_OK:43:value");
}

internal sealed class AutomaticService(int ownerThreadId)
{
    public int Calls { get; private set; }

    private void Started()
    {
        if (Environment.CurrentManagedThreadId != ownerThreadId)
        {
            throw new InvalidOperationException("CLR 实例方法必须在 owner 线程开始。");
        }
        Calls++;
    }

    public async Task<string> LoadTaskAsync(string value)
    {
        Started();
        await Task.Delay(10).ConfigureAwait(false);
        return value;
    }

    public async ValueTask<string> LoadValueTaskAsync(string value)
    {
        Started();
        await Task.Delay(10).ConfigureAwait(false);
        return value;
    }

    public async Task NotifyAsync()
    {
        Started();
        await Task.Delay(10).ConfigureAwait(false);
    }

    public async ValueTask NotifyValueAsync()
    {
        Started();
        await Task.Delay(10).ConfigureAwait(false);
    }
}

internal sealed record ResourceDto(string Id, string Content);

internal sealed class OwnerThreadScheduler : IHostContinuationScheduler, IDisposable
{
    private readonly ConcurrentQueue<Action> _callbacks = new();
    private readonly AutoResetEvent _posted = new(false);

    public OwnerThreadScheduler()
    {
        OwnerThreadId = Environment.CurrentManagedThreadId;
    }

    public int OwnerThreadId { get; }
    public List<int> CallbackThreads { get; } = new();
    public bool CheckAccess() => Environment.CurrentManagedThreadId == OwnerThreadId;

    public void Post(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _callbacks.Enqueue(callback);
        _posted.Set();
    }

    public void RunUntil(Func<bool> condition, TimeSpan timeout)
    {
        if (!CheckAccess())
        {
            throw new InvalidOperationException("The scheduler pump must run on its owner thread.");
        }

        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (_callbacks.TryDequeue(out var callback))
            {
                CallbackThreads.Add(Environment.CurrentManagedThreadId);
                callback();
                continue;
            }

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException("Timed out while pumping the owner event loop.");
            }

            _posted.WaitOne(remaining > TimeSpan.FromMilliseconds(100)
                ? TimeSpan.FromMilliseconds(100)
                : remaining);
        }
    }

    public void Dispose() => _posted.Dispose();
}
