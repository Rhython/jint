#nullable enable
using System.Collections.Concurrent;
using System.Diagnostics;
using Jint.Native;
using Jint.Runtime.Continuations;
#if !INVOCATION_SCOPE_MEASUREMENT
using BenchmarkDotNet.Attributes;
#endif

namespace Jint.Benchmark;

#if !INVOCATION_SCOPE_MEASUREMENT
/// <summary>
/// Phase-one same-engine invocation-scope costs. Each row creates and warms only its own
/// engine and workload; parsing, engine construction and fixture creation are outside measurement.
/// Construction is substantially more expensive than these individual warm calls and is deliberately
/// excluded. Pending rows include registration, child creation, dispatch, conversion, cleanup and
/// cancellation-source disposal, normalized per run. They do not isolate resume-only latency.
/// Batches are bounded and completely drained on every invocation, without IterationSetup.
/// The companion measurements project splits registration, retained heap and teardown diagnostics.
/// LegacyClosure controls ScopeClosureSwitch only; rope and pending rows are different workloads.
/// No cross-workload baseline ratios are generated. Pending timings include the host scheduler.
/// </summary>
[MemoryDiagnoser]
public class InvocationScopeBenchmark
{
    private const int BatchSize = 32;
    private ScopeCallWorkload _calls = null!;
    private ScopePendingWorkload _pending = null!;

    [GlobalSetup(Target = nameof(LegacyClosure))]
    public void SetupLegacy()
    {
        _calls = new ScopeCallWorkload(scoped: false, rope: false);
        LegacyClosure();
    }

    [GlobalSetup(Target = nameof(ScopeClosureSwitch))]
    public void SetupScope()
    {
        _calls = new ScopeCallWorkload(scoped: true, rope: false);
        ScopeClosureSwitch();
    }

    [GlobalSetup(Target = nameof(ScopeRopeAppend))]
    public void SetupRope()
    {
        _calls = new ScopeCallWorkload(scoped: true, rope: true);
        ScopeRopeAppend();
    }

    [GlobalSetup(Target = nameof(PendingRegisterAndResume))]
    public void SetupResume()
    {
        _pending = new ScopePendingWorkload(BatchSize);
        PendingRegisterAndResume();
    }

    [GlobalSetup(Target = nameof(PendingRegisterAndCancel))]
    public void SetupCancel()
    {
        _pending = new ScopePendingWorkload(BatchSize);
        PendingRegisterAndCancel();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _calls?.Dispose();
        _pending?.Dispose();
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double LegacyClosure() => _calls.CallBatch(BatchSize);

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double ScopeClosureSwitch() => _calls.CallBatch(BatchSize);

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double ScopeRopeAppend() => _calls.CallBatch(BatchSize);

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public void PendingRegisterAndResume()
    {
        _pending.StartBatch();
        _pending.FinishBatch(cancel: false);
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public void PendingRegisterAndCancel()
    {
        _pending.StartBatch();
        _pending.FinishBatch(cancel: true);
    }
}
#endif

// The standalone heap profiler compiles these same public-API host fixtures by source link.
internal sealed class ScopeCallWorkload : IDisposable
{
    private readonly Engine _engine = new();
    private readonly JsValue _function;
    private readonly JsScope? _a;
    private readonly JsScope? _b;

    internal ScopeCallWorkload(bool scoped, bool rope)
    {
        var script = Engine.PrepareScript(rope
            ? "var seed = 'abcdefgh'; seed += 'ijklmnop'; function run() { text = seed; text += 'q'; text += 'r'; return text.length; }"
            : "var score = 7; var run = (function () { var captured = 11; return function () { return score + captured; }; })();");
        if (scoped)
        {
            var parent = _engine.Advanced.CreateScope();
            _engine.Execute(script, parent);
            _function = _engine.GetValue("run", parent);
            _a = _engine.Advanced.CreateScope(parent.GlobalObject);
            _b = _engine.Advanced.CreateScope(parent.GlobalObject);
            _engine.SetValue("score", JsNumber.Create(13), _a);
            _engine.SetValue("score", JsNumber.Create(17), _b);
        }
        else
        {
            _engine.Execute(script);
            _function = _engine.GetValue("run");
        }

        var expected = rope ? 36 : scoped ? 52 : 36;
        if (CallBatch(2) != expected)
            throw new InvalidOperationException("Scope call fixture produced an unexpected result.");
    }

    internal double CallBatch(int count)
    {
        double sum = 0;
        for (var i = 0; i < count; i++)
        {
            sum += (_a is null
                ? _engine.Call(_function)
                : _engine.Call((i & 1) == 0 ? _a : _b!, _function)).AsNumber();
        }
        return sum;
    }

    public void Dispose() => _engine.Dispose();
}

internal sealed class ScopePendingWorkload : IDisposable
{
    private readonly Engine _engine = new();
    private readonly ScopeOwnerScheduler _scheduler = new();
    private readonly JsScope _parent;
    private readonly JsValue _function;
    private readonly Task<double>?[] _tasks;
    private readonly TaskCompletionSource<object?>?[] _sources;
    private readonly CancellationTokenSource?[] _cancellations;
    private TaskCompletionSource<object?>? _startingSource;

    internal ScopePendingWorkload(int count)
    {
        _tasks = new Task<double>?[count];
        _sources = new TaskCompletionSource<object?>?[count];
        _cancellations = new CancellationTokenSource?[count];
        _engine.SetValue("wait", _engine.Advanced.CreateHostContinuationFunction("wait",
            (_, _, _) => new ValueTask<object?>(_startingSource!.Task),
            resultConverter: static (_, value) => JsNumber.Create((int) value!)));
        _parent = _engine.Advanced.CreateScope();
        _engine.Execute(Engine.PrepareScript("var run = (function () { var captured = 11; return function () { var before = runId + captured; var result = wait(); return before + runId + result; }; })();"), _parent);
        _function = _engine.GetValue("run", _parent);
    }

    internal void StartBatch()
    {
        if (_tasks[0] is { IsCompleted: false })
            throw new InvalidOperationException("Previous pending batch has not been drained.");
        for (var i = 0; i < _tasks.Length; i++)
        {
            var scope = _engine.Advanced.CreateScope(_parent.GlobalObject);
            _engine.SetValue("runId", JsNumber.Create(i), scope);
            _sources[i] = _startingSource = new TaskCompletionSource<object?>();
            _cancellations[i] = new CancellationTokenSource();
            try
            {
                _tasks[i] = _engine.InvokeWithHostContinuationsAsync(_function, JsValue.Undefined,
                    [], scope, _scheduler, static (engine, value) =>
                    {
                        var scope = engine.Advanced.CurrentInvocationScope
                            ?? throw new InvalidOperationException("Completion converter lost its scope.");
                        return value.AsNumber() + scope.GlobalObject.Get("runId").AsNumber();
                    }, _cancellations[i]!.Token);
            }
            finally
            {
                _startingSource = null;
            }
            if (_tasks[i]!.IsCompleted)
                throw new InvalidOperationException("The fixture must suspend each run.");
        }
    }

    internal void FinishBatch(bool cancel)
    {
        // Reverse order exercises distinct run scopes rather than a single FIFO activation.
        for (var i = _tasks.Length - 1; i >= 0; i--)
        {
            if (cancel) _cancellations[i]!.Cancel();
            else _sources[i]!.SetResult(1);
        }
        _scheduler.PumpUntil(AllCompleted);
        for (var i = 0; i < _tasks.Length; i++)
        {
            var task = _tasks[i]!;
            if (cancel)
            {
                if (!task.IsCanceled) task.GetAwaiter().GetResult();
                if (!task.IsCanceled) throw new InvalidOperationException("Expected canceled run.");
                // Settle abandoned CLR operations too, keeping the host fixture bounded.
                _sources[i]!.TrySetResult(1);
            }
            else if (task.GetAwaiter().GetResult() != 3 * i + 12)
            {
                throw new InvalidOperationException("A resumed run observed the wrong scope.");
            }
            _cancellations[i]!.Dispose();
            _cancellations[i] = null;
            _sources[i] = null;
        }
        _scheduler.Drain();
        // Keep completed task identity for retained-heap diagnostics until the next batch.
    }

    private bool AllCompleted()
    {
        foreach (var task in _tasks)
            if (task is not { IsCompleted: true }) return false;
        return true;
    }

    internal void ReleaseTaskIdentities() => Array.Clear(_tasks);

    public void Dispose()
    {
        _engine.Dispose();
        foreach (var cancellation in _cancellations) cancellation?.Dispose();
        foreach (var source in _sources) source?.TrySetResult(1);
        _scheduler.Drain();
        _scheduler.Dispose();
    }
}

internal sealed class ScopeOwnerScheduler : IHostContinuationScheduler, IDisposable
{
    private readonly int _owner = Environment.CurrentManagedThreadId;
    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly AutoResetEvent _posted = new(false);

    public bool CheckAccess() => Environment.CurrentManagedThreadId == _owner;
    public void Post(Action callback) { _queue.Enqueue(callback); _posted.Set(); }

    internal void PumpUntil(Func<bool> done)
    {
        var timer = Stopwatch.StartNew();
        while (!done())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(30))
                throw new TimeoutException("Owner-thread benchmark scheduler timed out.");
            if (_queue.TryDequeue(out var callback)) callback();
            else _posted.WaitOne(1);
        }
        Drain();
    }

    internal void Drain()
    {
        while (_queue.TryDequeue(out var callback)) callback();
    }

    public void Dispose() => _posted.Dispose();
}
