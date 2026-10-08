#nullable enable
using BenchmarkDotNet.Attributes;
using Jint.Native;
using Jint.Runtime.Continuations;

namespace Jint.Benchmark;

/// <summary>
/// Each row owns an initialized catalog and warms only its own workload. Initialization measures
/// Engine construction, parsing and 5000 registrations; the other rows exclude that cost.
/// Batch rows include task, scheduler and cancellation allocations as a real host operation does.
/// </summary>
[MemoryDiagnoser]
public class SharedScriptRuntimeBenchmark
{
    private const int BatchSize = 100;
    private Engine _engine = null!;
    private JsValue _function = null!;
    private readonly OwnerQueue _scheduler = new();
    private readonly List<TaskCompletionSource<object?>> _pending = new();
    private Task<double>[] _runs = null!;

    [GlobalSetup(Target = nameof(SequentialCalls))]
    public void SetupSequential()
    {
        Setup(wait: false);
        SequentialCalls();
    }

    [GlobalSetup(Target = nameof(SuspendAndResumeBatch))]
    public void SetupResume()
    {
        Setup(wait: true);
        SuspendAndResumeBatch();
    }

    [GlobalSetup(Target = nameof(SuspendAndCancelBatch))]
    public void SetupCancel()
    {
        Setup(wait: true);
        SuspendAndCancelBatch();
    }

    private void Setup(bool wait)
    {
        _engine = new Engine();
        _engine.SetValue("wait", _engine.Advanced.CreateHostContinuationFunction("wait", (_, _, _) =>
        {
            var source = new TaskCompletionSource<object?>();
            _pending.Add(source);
            return new ValueTask<object?>(source.Task);
        }, resultConverter: static (_, result) => (int) result!));
        _function = Initialize(_engine, wait);
        _runs = new Task<double>[BatchSize];
    }

    private static JsValue Initialize(Engine engine, bool wait)
    {
        engine.Modules.Add("catalog", "export const entries = []; for (let id=0; id<5000; id++) entries.push(ctx => id + "
            + (wait ? "wait(ctx)" : "ctx") + ");");
        var entries = engine.Modules.Import("catalog").Get("entries").AsObject();
        var function = entries.Get("4321");
        return function;
    }

    [Benchmark]
    public void InitializeCatalog()
    {
        using var engine = new Engine();
        Initialize(engine, wait: false);
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public void SequentialCalls()
    {
        for (var i = 0; i < BatchSize; i++)
        {
            var result = _engine.InvokeWithHostContinuationsAsync(_function, JsValue.Undefined, [i], _scheduler,
                static (_, value) => value.AsNumber()).GetAwaiter().GetResult();
            if (result != 4321 + i) throw new InvalidOperationException("Incorrect shared closure result.");
        }
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public void SuspendAndResumeBatch()
    {
        for (var i = 0; i < BatchSize; i++)
            _runs[i] = _engine.InvokeWithHostContinuationsAsync(_function, JsValue.Undefined, [i], _scheduler,
                static (_, value) => value.AsNumber());
        for (var i = BatchSize - 1; i >= 0; i--) _pending[i].SetResult(i);
        _scheduler.Drain();
        for (var i = 0; i < BatchSize; i++)
            if (_runs[i].GetAwaiter().GetResult() != 4321 + i) throw new InvalidOperationException("Mismatched response.");
        _pending.Clear();
        Array.Clear(_runs, 0, _runs.Length);
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public void SuspendAndCancelBatch()
    {
        using var cancellation = new CancellationTokenSource();
        for (var i = 0; i < BatchSize; i++)
            _runs[i] = _engine.InvokeWithHostContinuationsAsync(_function, JsValue.Undefined, [i], _scheduler,
                static (_, value) => value.AsNumber(), cancellation.Token);
        cancellation.Cancel();
        _scheduler.Drain();
        for (var i = 0; i < BatchSize; i++)
        {
            try { _runs[i].GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { continue; }
            throw new InvalidOperationException("Run was not cancelled.");
        }
        foreach (var pending in _pending) pending.SetResult(0);
        _pending.Clear();
        Array.Clear(_runs, 0, _runs.Length);
    }

    [GlobalCleanup]
    public void Cleanup() => _engine?.Dispose();

    private sealed class OwnerQueue : IHostContinuationScheduler
    {
        private readonly Queue<Action> _queue = new();
        public bool CheckAccess() => true;
        public void Post(Action callback) => _queue.Enqueue(callback);
        internal void Drain() { while (_queue.Count != 0) _queue.Dequeue()(); }
    }
}
