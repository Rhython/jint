#nullable enable
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Jint.Native;
using Jint.Runtime.Continuations;

namespace Jint.Benchmark;

/// <summary>Managed live-heap diagnostic; throughput and allocations belong to the BDN rows.</summary>
internal static class SharedScriptRuntimeFootprint
{
    internal static int Run()
    {
        const int count = 1000;
        using var engine = new Engine();
        var pending = new List<TaskCompletionSource<object?>>();
        var scheduler = new OwnerQueue();
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait", (_, _, _) =>
        {
            var source = new TaskCompletionSource<object?>();
            pending.Add(source);
            return new ValueTask<object?>(source.Task);
        }, resultConverter: static (_, _) => 1));
        engine.Modules.Add("catalog", "export const entries=[]; for(let id=0;id<5000;id++) entries.push(ctx => id + ctx.value + wait());");
        var entries = engine.Modules.Import("catalog").Get("entries");
        var function = entries.AsObject().Get("1234");
        var baseline = GC.GetTotalMemory(forceFullCollection: true);
        var suspendedBytes = MeasureBatch(engine, function, scheduler, pending, count);
        var after = GC.GetTotalMemory(forceFullCollection: true);
        Console.WriteLine($"Framework={RuntimeInformation.FrameworkDescription}; OS={RuntimeInformation.OSDescription}; Architecture={RuntimeInformation.ProcessArchitecture}");
        Console.WriteLine($"Catalog=5000; Runs={count}; SharedFunction=true; InitializationCount=1");
        Console.WriteLine($"BaselineManagedBytes={baseline}; SuspendedManagedBytes={suspendedBytes}; SuspendedDeltaBytes={suspendedBytes - baseline}; AfterCompletionManagedBytes={after}");
        Console.WriteLine("Scope=managed live heap including host tasks, queue, contexts and engine frames; excludes native heap and historical module versions.");
        GC.KeepAlive(engine);
        GC.KeepAlive(function);
        GC.KeepAlive(entries);
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MeasureBatch(Engine engine, JsValue function, OwnerQueue scheduler,
        List<TaskCompletionSource<object?>> pending, int count)
    {
        var tasks = new Task<double>[count];
        for (var i = 0; i < count; i++)
        {
            var context = new JsObject(engine);
            context.Set("value", i);
            tasks[i] = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [context], scheduler,
                static (_, value) => value.AsNumber());
        }
        var suspended = GC.GetTotalMemory(forceFullCollection: true);
        for (var i = count - 1; i >= 0; i--) pending[i].SetResult(1);
        scheduler.Drain();
        for (var i = 0; i < count; i++)
            if (tasks[i].GetAwaiter().GetResult() != 1235 + i) throw new InvalidOperationException("Incorrect run result.");
        pending.Clear();
        return suspended;
    }

    private sealed class OwnerQueue : IHostContinuationScheduler
    {
        private readonly Queue<Action> _queue = new();
        public bool CheckAccess() => true;
        public void Post(Action callback) => _queue.Enqueue(callback);
        internal void Drain() { while (_queue.Count != 0) _queue.Dequeue()(); }
    }
}
