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
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine("HOST_CONTINUATION_AOT_FAILED:" + exception);
    return 1;
}

// 反射式对象绑定仍要求宿主保留暴露的方法及泛型 awaitable 提取成员。
[DynamicDependency(DynamicallyAccessedMemberTypes.PublicMethods, typeof(AutomaticService))]
[DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Task<string>))]
[DynamicDependency(DynamicallyAccessedMemberTypes.PublicMethods, typeof(ValueTask<string>))]
static AutomaticService CreateAutomaticService(int ownerThreadId) => new(ownerThreadId);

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
