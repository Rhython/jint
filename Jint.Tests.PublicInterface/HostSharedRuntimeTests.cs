#nullable enable
// Each test drives an explicit owner queue before synchronously reading completed tasks.
#pragma warning disable xUnit1031
using System.Collections.Concurrent;
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Continuations;

namespace Jint.Tests.PublicInterface;

public sealed partial class HostSharedRuntimeTests
{
    [Fact]
    public void SameFunctionPreservesArgumentsThisLocalsAndIdentityAcrossThreeWaits()
    {
        using var host = new Fixture();
        var function = host.Engine.Evaluate("""
            (function (name) {
                let initialThis = this.tag, initialArgument = arguments[0];
                let sum = 0;
                for (let i = 0; i < 3; i++) sum += wait(name + i);
                if (initialThis !== this.tag || initialArgument !== arguments[0]) throw Error('call state changed');
                return this.tag + ':' + arguments[0] + ':' + sum;
            })
            """);
        var aThis = host.Engine.Evaluate("({tag:'A'})");
        var bThis = host.Engine.Evaluate("({tag:'B'})");
        JsValue[] arguments = ["a"];
        var a = host.Start(function, aThis, arguments);
        arguments[0] = "corrupted";
        // Construction from public value APIs is supported while other runs are suspended.
        var context = new JsObject(host.Engine);
        context.Set("tag", "unused");
        var b = host.Start(function, bThis, ["b"]);
        Assert.Null(host.Engine.CurrentHostContinuationIdentity);
        var aId = host.Requests["a0"].Identity;
        var bId = host.Requests["b0"].Identity;
        Assert.NotSame(aId, bId);
        Assert.Equal(host.Engine.HostContinuationGeneration, aId.EngineGeneration);
        for (var i = 0; i < 3; i++)
        {
            host.Answer("b" + i, 20 + i);
            host.PumpUntil(() => i == 2 ? b.IsCompleted : host.Requests.ContainsKey("b" + (i + 1)));
            Assert.Same(bId, host.Converted.Last());
            Assert.False(a.IsCompleted);
            host.Answer("a" + i, 10 + i);
            host.PumpUntil(() => i == 2 ? a.IsCompleted : host.Requests.ContainsKey("a" + (i + 1)));
            Assert.Same(aId, host.Converted.Last());
        }
        Assert.Equal("A:a:33", a.GetAwaiter().GetResult());
        Assert.Equal("B:b:63", b.GetAwaiter().GetResult());
        Assert.Equal(6, host.Converted.Count);
        Assert.Null(host.Engine.HostContinuationFailure);
    }

    [Fact]
    public void CancellationAndThrowOnlyEndTheirOwnRuns()
    {
        using var host = new Fixture();
        using var cancel = new CancellationTokenSource();
        var function = host.Engine.Evaluate("(name => { let answer = wait(name); if (name === 'throw') throw Error('bad'); return name + answer; })");
        var a = host.Start(function, JsValue.Undefined, ["cancel"], cancel.Token);
        var b = host.Start(function, JsValue.Undefined, ["ok"]);
        var c = host.Start(function, JsValue.Undefined, ["throw"]);
        cancel.Cancel();
        host.PumpUntil(() => a.IsCompleted);
        Assert.ThrowsAny<OperationCanceledException>(() => a.GetAwaiter().GetResult());
        host.Answer("throw", 1);
        host.PumpUntil(() => c.IsCompleted);
        Assert.Throws<JavaScriptException>(() => c.GetAwaiter().GetResult());
        Assert.False(b.IsCompleted);
        host.Answer("ok", 2);
        host.PumpUntil(() => b.IsCompleted);
        Assert.Equal("ok2", b.GetAwaiter().GetResult());
        host.Answer("cancel", 3);
        Assert.Equal(2, host.Converted.Count);
        Assert.Null(host.Engine.HostContinuationFailure);
    }

    [Fact]
    public void ModuleRegistersFiveThousandClosuresOnce()
    {
        using var host = new Fixture();
        var catalog = new List<JsValue>();
        host.Engine.SetValue("register", new Action<JsValue>(catalog.Add));
        host.Engine.Modules.Add("content", """
            for (let id = 0; id < 5000; id++) register(ctx => id + ctx);
            export const initialized = 1;
            """);
        host.Engine.Modules.Import("content");
        Assert.Equal(5000, catalog.Count);
        var function = catalog[4321];
        for (var i = 0; i < 100; i++)
        {
            Assert.Equal((4321 + i).ToString(), host.Start(function, JsValue.Undefined, [i]).GetAwaiter().GetResult());
            Assert.Same(function, catalog[4321]);
        }
        Assert.Equal(5000, catalog.Count);
    }

    [Fact]
    public void ForeignObjectsAndUnsupportedFunctionsAreRejectedBeforeExecution()
    {
        using var host = new Fixture();
        using var foreign = new Engine();
        var ordinary = host.Engine.Evaluate("(x => wait('bad'))");
        Assert.Throws<InvalidOperationException>(() => { _ = host.Start(foreign.Evaluate("(() => 1)"), JsValue.Undefined, []); });
        Assert.Throws<InvalidOperationException>(() => { _ = host.Start(ordinary, JsValue.Undefined, [new JsObject(foreign)]); });
        foreach (var source in new[] {"(async () => 1)", "(function*(){})", "(class {})", "(() => 1).bind(null)"})
        {
            var function = host.Engine.Evaluate(source);
            Assert.Throws<NotSupportedException>(() => { _ = host.Start(function, JsValue.Undefined, []); });
        }
        Assert.Empty(host.Requests);
    }

    [Fact]
    public void DisposeEndsAllRunsAndOldCompletionsCannotReachNewEngine()
    {
        using var host = new Fixture();
        var function = host.Engine.Evaluate("(x => {function nested() {return wait(x);} return nested();})");
        var a = host.Start(function, JsValue.Undefined, ["a"]);
        var b = host.Start(function, JsValue.Undefined, ["b"]);
        host.Engine.Dispose();
        Assert.Throws<ObjectDisposedException>(() => a.GetAwaiter().GetResult());
        Assert.Throws<ObjectDisposedException>(() => b.GetAwaiter().GetResult());
        using var replacement = new Fixture();
        Assert.NotEqual(host.Engine.HostContinuationGeneration, replacement.Engine.HostContinuationGeneration);
        host.Answer("a", 1);
        host.Answer("b", 2);
        Assert.Empty(host.Converted);
        Assert.Equal(3, replacement.Engine.Evaluate("1+2").AsNumber());
    }

    [Fact]
    public void SharedClosureAndIntermediateOperandsAreNotReplayed()
    {
        using var host = new Fixture();
        var function = host.Engine.Evaluate("""
            (() => {
                let count = 0;
                function callee() { count++; return (x,y) => x + y; }
                return name => { let local = ++count; return callee()(local, wait(name)) + ':' + count; };
            })()
            """);
        var a = host.Start(function, JsValue.Undefined, ["a"]);
        var b = host.Start(function, JsValue.Undefined, ["b"]);
        host.Answer("b", 20);
        host.PumpUntil(() => b.IsCompleted);
        Assert.Equal("23:4", b.GetAwaiter().GetResult());
        host.Answer("a", 10);
        host.PumpUntil(() => a.IsCompleted);
        Assert.Equal("11:4", a.GetAwaiter().GetResult());
    }

    [Fact]
    public void RecursiveFramesAndFinallyBelongToTheirRun()
    {
        using var host = new Fixture();
        var function = host.Engine.Evaluate("""
            (name => {
                let finalizers = 0;
                function recurse(n) {
                    try { return n ? recurse(n - 1) + n : wait(name); }
                    finally { finalizers++; }
                }
                let result = recurse(4);
                return name + ':' + result + ':' + finalizers;
            })
            """);
        var a = host.Start(function, JsValue.Undefined, ["a"]);
        var b = host.Start(function, JsValue.Undefined, ["b"]);
        host.Answer("b", 20);
        host.PumpUntil(() => b.IsCompleted);
        host.Answer("a", 10);
        host.PumpUntil(() => a.IsCompleted);
        Assert.Equal("a:20:5", a.GetAwaiter().GetResult());
        Assert.Equal("b:30:5", b.GetAwaiter().GetResult());
    }

    [Fact]
    public void ReentryAndDisposeDuringOperationAreControlledRejections()
    {
        using var host = new Fixture();
        var leaf = host.Engine.Evaluate("(() => 42)");
        var calls = 0;
        host.Engine.SetValue("check", new Action(() =>
        {
            calls++;
            Assert.NotNull(host.Engine.CurrentHostContinuationIdentity);
            Assert.Throws<InvalidOperationException>(() => { _ = host.Start(leaf, JsValue.Undefined, []); });
            Assert.Throws<InvalidOperationException>(host.Engine.Dispose);
        }));
        var function = host.Engine.Evaluate("(name => {check(); return wait(name);})");
        var a = host.Start(function, JsValue.Undefined, ["a"]);
        var b = host.Start(function, JsValue.Undefined, ["b"]);
        Assert.Equal(2, calls);
        host.Answer("a", 1);
        host.PumpUntil(() => a.IsCompleted);
        host.Answer("b", 2);
        host.PumpUntil(() => b.IsCompleted);
        Assert.Null(host.Engine.HostContinuationFailure);
        Assert.Equal("42", host.Start(leaf, JsValue.Undefined, []).GetAwaiter().GetResult());
    }

    [Theory]
    [InlineData("(() => Promise.resolve(1))")]
    [InlineData("(() => { (async () => wait('bad'))(); })")]
    [InlineData("(() => { (function*(){wait('bad')})(); })")]
    [InlineData("((x = wait('bad')) => x)")]
    [InlineData("(() => [1].map(wait))")]
    [InlineData("(() => wait.call(null, 'bad'))")]
    [InlineData("(() => wait.apply(null, ['bad']))")]
    public void UnsupportedBoundariesRejectBeforeHostOperation(string source)
    {
        using var host = new Fixture();
        var supported = host.Engine.Evaluate("(x => wait(x))");
        var unsupported = host.Engine.Evaluate(source);
        var waiting = host.Start(supported, JsValue.Undefined, ["good"]);
        var rejected = host.Start(unsupported, JsValue.Undefined, []);
        Assert.Throws<JavaScriptException>(() => rejected.GetAwaiter().GetResult());
        Assert.Single(host.Requests);
        Assert.False(waiting.IsCompleted);
        host.Answer("good", 7);
        host.PumpUntil(() => waiting.IsCompleted);
        Assert.Equal("7", waiting.GetAwaiter().GetResult());
        Assert.Null(host.Engine.HostContinuationFailure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConverterFailureIsAttributedAndDoesNotPoisonAnotherRun(bool finalConverter)
    {
        using var host = new Fixture();
        var failure = new InvalidOperationException("conversion");
        host.Engine.SetValue("badResult", host.Engine.Advanced.CreateHostContinuationFunction(
            "badResult", (_, _, _) => new ValueTask<object?>(1), resultConverter: (_, _) => throw failure));
        var function = host.Engine.Evaluate("(x => wait(x))");
        var bad = host.Engine.Evaluate("(() => badResult())");
        var b = host.Start(function, JsValue.Undefined, ["b"]);
        Task<string> a = finalConverter
            ? host.Engine.InvokeWithHostContinuationsAsync<string>(function, JsValue.Undefined, ["a"], host,
                (_, _) => throw failure)
            : host.Start(bad, JsValue.Undefined, []);
        if (finalConverter) host.Answer("a", 1);
        host.PumpUntil(() => a.IsCompleted);
        Assert.Same(failure, Record.Exception(() => a.GetAwaiter().GetResult()));
        Assert.Equal(finalConverter ? HostContinuationFailurePhase.CompletionConversion : HostContinuationFailurePhase.ResultConversion,
            host.Engine.LastHostContinuationDiagnostic!.Phase);
        Assert.False(host.Engine.LastHostContinuationDiagnostic.DisablesEngine);
        host.Answer("b", 2);
        host.PumpUntil(() => b.IsCompleted);
        Assert.Equal("2", b.GetAwaiter().GetResult());
        Assert.Null(host.Engine.HostContinuationFailure);
    }

    [Fact]
    public void SharedFunctionTreeSelectsOnlyTheRunsOwnBranchAndFixedEntryData()
    {
        using var host = new Fixture();
        host.Engine.Modules.Add("tree", """
            const tree = {
                options: [
                    {run(ctx) { return 'left:' + ctx; }},
                    {run(ctx) { return 'right:' + ctx; }}
                ],
                run(ctx) { const choice = wait(ctx); return this.options[choice].run(ctx); }
            };
            export const entries = [];
            for (const [id, detail] of [[100, 10], [200, 20]]) {
                entries.push(ctx => id + ':' + detail + ':' + tree.run(ctx));
            }
            export function snapshot() { return JSON.stringify(tree); }
            """);
        var module = host.Engine.Modules.Import("tree");
        var snapshot = module.Get("snapshot");
        var before = host.Engine.Invoke(snapshot).AsString();
        var entries = module.Get("entries").AsObject();
        var first = entries.Get("0");
        var second = entries.Get("1");
        var a = host.Start(first, JsValue.Undefined, ["a"]);
        var b = host.Start(first, JsValue.Undefined, ["b"]);
        var c = host.Start(second, JsValue.Undefined, ["c"]);
        var d = host.Start(second, JsValue.Undefined, ["d"]);
        var bCompletion = host.Requests["b"].Completion;
        DedicatedThread.Run(() => bCompletion.SetResult(1));
        host.PumpUntil(() => b.IsCompleted);
        var aCompletion = host.Requests["a"].Completion;
        DedicatedThread.Run(() => aCompletion.SetResult(0));
        host.PumpUntil(() => a.IsCompleted);
        host.Answer("c", 1);
        host.PumpUntil(() => c.IsCompleted);
        host.Answer("d", 0);
        host.PumpUntil(() => d.IsCompleted);
        Assert.Equal("100:10:left:a", a.GetAwaiter().GetResult());
        Assert.Equal("100:10:right:b", b.GetAwaiter().GetResult());
        Assert.Equal("200:20:right:c", c.GetAwaiter().GetResult());
        Assert.Equal("200:20:left:d", d.GetAwaiter().GetResult());
        Assert.Equal(4, host.Converted.Count);
        Assert.Equal(before, host.Engine.Invoke(snapshot).AsString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequestAndOperationFailuresAreCatchableWithTheirOriginalPhase(bool requestFailure)
    {
        using var host = new Fixture();
        var operations = 0;
        host.Engine.SetValue("fail", host.Engine.Advanced.CreateHostContinuationFunction<string, int>(
            "fail", (_, _) => requestFailure ? throw new InvalidOperationException("request") : "request",
            (_, _) => { operations++; throw new InvalidOperationException("operation"); }, static (_, value) => value));
        var fail = host.Engine.Evaluate("(() => { try { fail(); } catch(e) { return 'caught'; } })");
        var good = host.Engine.Evaluate("(x => wait(x))");
        var b = host.Start(good, JsValue.Undefined, ["b"]);
        var a = host.Start(fail, JsValue.Undefined, []);
        host.PumpUntil(() => a.IsCompleted);
        Assert.Equal("caught", a.GetAwaiter().GetResult());
        Assert.Equal(requestFailure ? 0 : 1, operations);
        Assert.Equal(requestFailure ? HostContinuationFailurePhase.Request : HostContinuationFailurePhase.Operation,
            host.Engine.LastHostContinuationDiagnostic!.Phase);
        Assert.False(b.IsCompleted);
        host.Answer("b", 2);
        host.PumpUntil(() => b.IsCompleted);
        Assert.Equal("2", b.GetAwaiter().GetResult());
        Assert.Null(host.Engine.HostContinuationFailure);
    }

    private sealed record Request(HostContinuationIdentity Identity, TaskCompletionSource<int> Completion);

    private sealed class Fixture : IHostContinuationScheduler, IDisposable
    {
        private readonly int _owner = Environment.CurrentManagedThreadId;
        private readonly ConcurrentQueue<Action> _queue = new();
        private readonly AutoResetEvent _posted = new(false);
        internal Engine Engine { get; } = new();
        internal Dictionary<string, Request> Requests { get; } = new();
        internal List<HostContinuationIdentity> Converted { get; } = new();

        internal Fixture()
        {
            Engine.SetValue("wait", Engine.Advanced.CreateHostContinuationFunction<string, int>(
                "wait",
                (_, args) => args[0].AsString(),
                (request, _) =>
                {
                    Assert.True(CheckAccess());
                    var pending = new TaskCompletionSource<int>();
                    Requests.Add(request, new Request(Engine.CurrentHostContinuationIdentity!, pending));
                    return new ValueTask<int>(pending.Task);
                },
                (engine, value) =>
                {
                    Assert.True(CheckAccess());
                    Converted.Add(engine.CurrentHostContinuationIdentity!);
                    return value;
                }));
        }

        public bool CheckAccess() => Environment.CurrentManagedThreadId == _owner;
        public void Post(Action callback) { _queue.Enqueue(callback); _posted.Set(); }
        internal Task<string> Start(JsValue function, JsValue receiver, JsValue[] args, CancellationToken token = default)
            => Engine.InvokeWithHostContinuationsAsync(function, receiver, args, this, static (_, v) => v.ToString(), token);
        internal void Answer(string key, int value) => Requests[key].Completion.SetResult(value);
        internal void PumpUntil(Func<bool> condition)
        {
            var timeout = DateTime.UtcNow.AddSeconds(10);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < timeout, "Owner queue timed out");
                if (_queue.TryDequeue(out var callback)) callback();
                else _posted.WaitOne(10);
            }
        }
        public void Dispose() { Engine.Dispose(); _posted.Dispose(); }
    }
}
