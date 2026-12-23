#nullable enable
// These tests intentionally drive a single-thread owner scheduler synchronously. Awaiting the
// returned task would let the test framework resume on another thread and invalidate the invariant
// under test, so blocking result inspection is deliberate after the scheduler has completed it.
#pragma warning disable xUnit1031

using System.Collections.Concurrent;
using System.Threading;
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Continuations;

namespace Jint.Tests.Runtime;

public sealed class HostContinuationTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void ExecutesUnchangedSequentialWorkflowOnOwnerThread()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        var observedThreads = new List<int>();
        var converterThreads = new List<int>();

        HostContinuationFunction Deferred(
            string name,
            Func<JsValue[], string> snapshot,
            HostContinuationResultConverter converter)
        {
            return engine.Advanced.CreateHostContinuationFunction(
                name,
                (_, arguments, _) =>
                {
                    Assert.True(scheduler.CheckAccess());
                    observedThreads.Add(Environment.CurrentManagedThreadId);
                    var request = new PendingRequest(name, snapshot(arguments));
                    requests.Enqueue(request);
                    return new ValueTask<object?>(request.Completion.Task);
                },
                resultConverter: (e, value) =>
                {
                    Assert.True(scheduler.CheckAccess());
                    converterThreads.Add(Environment.CurrentManagedThreadId);
                    return converter(e, value);
                });
        }

        var ask = Deferred("askInput", a => a[0].AsString(), static (_, value) => JsString.Create((string) value!));
        var load = Deferred("loadResource", a => a[0].AsString(), static (e, value) =>
        {
            var result = (ResourceResult) value!;
            var resource = e.Realm.Intrinsics.Object.Construct(Arguments.Empty);
            resource.Set("content", JsString.Create(result.Content));
            return resource;
        });
        var send = Deferred("send", a => a[0].AsString(), static (_, value) => JsString.Create((string) value!));

        engine.SetValue("askInput", ask)
            .SetValue("loadResource", load)
            .SetValue("send", send)
            .Execute("globalThis.user = { askInput, send }; globalThis.api = { loadResource };");

        var task = engine.EvaluateWithHostContinuationsAsync(
            """
            let answer = user.askInput("which one you want to load");
            let resource = api.loadResource(answer);
            let data = user.send(resource.content);
            data;
            """,
            scheduler,
            static (_, value) => value.AsString());

        Assert.False(task.IsCompleted);
        CompleteNext(requests, "askInput", "which one you want to load", "r-1");
        scheduler.RunUntil(() => requests.Count == 1 || task.IsCompleted, TestTimeout);
        CompleteNext(requests, "loadResource", "r-1", new ResourceResult("payload"));
        scheduler.RunUntil(() => requests.Count == 1 || task.IsCompleted, TestTimeout);
        CompleteNext(requests, "send", "payload", "sent:payload");
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);

        Assert.Equal("sent:payload", task.GetAwaiter().GetResult());
        Assert.All(observedThreads, id => Assert.Equal(scheduler.OwnerThreadId, id));
        Assert.All(converterThreads, id => Assert.Equal(scheduler.OwnerThreadId, id));
        Assert.True(scheduler.PostCount >= 3);
    }

    [Fact]
    public void SynchronousHostCompletionStillResumesOnLaterTurn()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var handlerCalls = 0;
        var converterCalls = 0;

        var host = engine.Advanced.CreateHostContinuationFunction(
            "host",
            (_, _, _) =>
            {
                Assert.True(scheduler.CheckAccess());
                handlerCalls++;
                return new ValueTask<object?>("ok");
            },
            resultConverter: (_, value) =>
            {
                Assert.True(scheduler.CheckAccess());
                converterCalls++;
                return JsString.Create((string) value!);
            });
        engine.SetValue("host", host);

        var task = engine.EvaluateWithHostContinuationsAsync(
            "let side = 0; side++; let value = host(); side + ':' + value;",
            scheduler,
            static (_, value) => value.AsString());

        Assert.False(task.IsCompleted);
        Assert.Equal(1, handlerCalls);
        Assert.Equal(0, converterCalls);
        Assert.Equal(1, scheduler.PendingCount);

        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        Assert.Equal("1:ok", task.GetAwaiter().GetResult());
        Assert.Equal(1, handlerCalls);
        Assert.Equal(1, converterCalls);
    }

    [Fact]
    public void ResumesNestedOrdinaryFunctionsAndMultipleEffectsInSameChild()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        engine.SetValue("host", CreateDeferredStringHost(engine, scheduler, requests));

        var task = engine.EvaluateWithHostContinuationsAsync(
            """
            function leaf(value) {
                let first = host(value);
                let second = host(first);
                return second + 1;
            }
            function middle(value) { return leaf(value) * 2; }
            function root() { return middle("a") + 3; }
            root();
            """,
            scheduler,
            static (_, value) => value.AsNumber());

        CompleteNext(requests, "host", "a", "4");
        scheduler.RunUntil(() => requests.Count == 1 || task.IsCompleted, TestTimeout);
        CompleteNext(requests, "host", "4", 5);
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);

        Assert.Equal(15, task.GetAwaiter().GetResult());
    }

    [Fact]
    public void DoesNotReplayResolvedCalleeOrEarlierArguments()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        engine.SetValue("host", CreateDeferredStringHost(engine, scheduler, requests));

        var task = engine.EvaluateWithHostContinuationsAsync(
            """
            let calleeGets = 0;
            let argumentEffects = 0;
            const holder = {
                get fn() {
                    calleeGets++;
                    return (left, right) => left + right;
                }
            };
            let result = holder.fn(argumentEffects++, host("x"));
            `${calleeGets}:${argumentEffects}:${result}`;
            """,
            scheduler,
            static (_, value) => value.AsString());

        CompleteNext(requests, "host", "x", 7);
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);

        Assert.Equal("1:1:7", task.GetAwaiter().GetResult());
    }

    [Fact]
    public void NonCallableAfterSuspendedArgumentThrowsAndLeavesEngineUsable()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        engine.SetValue("host", CreateDeferredStringHost(engine, scheduler, requests));

        var task = engine.EvaluateWithHostContinuationsAsync(
            "const notCallable = 1; notCallable(host('argument'));",
            scheduler,
            static (_, value) => value.ToString());

        CompleteNext(requests, "host", "argument", "done");
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);

        var exception = Assert.Throws<JavaScriptException>(() => task.GetAwaiter().GetResult());
        Assert.Contains("not a function", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, engine.Evaluate("[1, 2, 3].length").AsNumber());
    }

    [Fact]
    public void PreservesArgumentsObjectAcrossSuspension()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        engine.SetValue("host", CreateDeferredStringHost(engine, scheduler, requests));

        var task = engine.EvaluateWithHostContinuationsAsync(
            """
            function f() {
                let before = arguments[0];
                let value = host(arguments[1]);
                return before + ':' + value + ':' + arguments[0];
            }
            f('left', 'request');
            """,
            scheduler,
            static (_, value) => value.AsString());

        CompleteNext(requests, "host", "request", "answer");
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        Assert.Equal("left:answer:left", task.GetAwaiter().GetResult());
    }

    [Fact]
    public void KeepsArgumentsMappedForClosureAfterSuspendedCallReturns()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        engine.SetValue("host", CreateDeferredStringHost(engine, scheduler, requests));

        var task = engine.EvaluateWithHostContinuationsAsync(
            """
            function f(a) {
                let args = arguments;
                host('request');
                return { set: v => { a = v; }, get: () => args[0] };
            }
            let captured = f('before');
            captured.set('after');
            captured.get();
            """,
            scheduler,
            static (_, value) => value.AsString());

        CompleteNext(requests, "host", "request", "answer");
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        Assert.Equal("after", task.GetAwaiter().GetResult());
    }

    [Fact]
    public void SupportsRepeatedSuspensionInsideLoop()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        engine.SetValue("host", CreateDeferredStringHost(engine, scheduler, requests));

        var task = engine.EvaluateWithHostContinuationsAsync(
            "let total = 0; for (let i = 0; i < 3; i++) total += host(String(i)); total;",
            scheduler,
            static (_, value) => value.AsNumber());

        for (var i = 0; i < 3; i++)
        {
            CompleteNext(requests, "host", i.ToString(), i + 1);
            scheduler.RunUntil(() => task.IsCompleted || requests.Count == 1, TestTimeout);
        }

        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        Assert.Equal(6, task.GetAwaiter().GetResult());
    }

    [Fact]
    public void PreservesConstructorGetterAndArgumentsBeforeNew()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        engine.SetValue("host", CreateDeferredStringHost(engine, scheduler, requests));

        var task = engine.EvaluateWithHostContinuationsAsync(
            """
            let getterCalls = 0;
            let argumentEffects = 0;
            const holder = {
                get C() {
                    getterCalls++;
                    return class Box {
                        constructor(left, right) { this.value = left + right; }
                    };
                }
            };
            const box = new holder.C(argumentEffects++, host('new'));
            `${getterCalls}:${argumentEffects}:${box.value}`;
            """,
            scheduler,
            static (_, value) => value.AsString());

        CompleteNext(requests, "host", "new", 9);
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        Assert.Equal("1:1:9", task.GetAwaiter().GetResult());
    }

    [Fact]
    public void InjectsHostFailureAtOriginalCallAndRunsFinallyOnce()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        engine.SetValue("host", CreateDeferredStringHost(engine, scheduler, requests));

        var task = engine.EvaluateWithHostContinuationsAsync(
            """
            let finallyCount = 0;
            let caught = '';
            function run() {
                try {
                    return host('failure');
                } catch (error) {
                    caught = error.message;
                    return 'caught';
                } finally {
                    finallyCount++;
                }
            }
            run() + ':' + finallyCount + ':' + caught;
            """,
            scheduler,
            static (_, value) => value.AsString());

        var pending = Dequeue(requests, "host", "failure");
        pending.Completion.SetException(new InvalidOperationException("boom"));
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);

        Assert.Equal("caught:1:boom", task.GetAwaiter().GetResult());
    }

    [Fact]
    public void DrainsMicrotasksAtExternalSuspensionBoundary()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        engine.SetValue("host", CreateDeferredStringHost(engine, scheduler, requests));

        var task = engine.EvaluateWithHostContinuationsAsync(
            """
            const log = [];
            Promise.resolve().then(() => log.push('microtask'));
            host('pause');
            log.push('after');
            log.join(',');
            """,
            scheduler,
            static (_, value) => value.AsString());

        CompleteNext(requests, "host", "pause", "ok");
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        Assert.Equal("microtask,after", task.GetAwaiter().GetResult());
    }

    [Fact]
    public void GenericHostAndCompletionConvertersRunOnOwnerThread()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var operationThread = 0;
        var hostConverterThread = 0;
        var completionConverterThread = 0;

        var length = engine.Advanced.CreateHostContinuationFunction<string, int>(
            "length",
            (_, arguments) => arguments[0].AsString(),
            (request, _) =>
            {
                operationThread = Environment.CurrentManagedThreadId;
                return new ValueTask<int>(request.Length);
            },
            (_, result) =>
            {
                hostConverterThread = Environment.CurrentManagedThreadId;
                return JsNumber.Create(result);
            });
        engine.SetValue("length", length);

        var task = engine.EvaluateWithHostContinuationsAsync(
            "length('abcd') + 1;",
            scheduler,
            (_, value) =>
            {
                completionConverterThread = Environment.CurrentManagedThreadId;
                return value.AsNumber();
            });

        Assert.False(task.IsCompleted);
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        Assert.Equal(5, task.GetAwaiter().GetResult());
        Assert.Equal(scheduler.OwnerThreadId, operationThread);
        Assert.Equal(scheduler.OwnerThreadId, hostConverterThread);
        Assert.Equal(scheduler.OwnerThreadId, completionConverterThread);
    }

    [Fact]
    public void CancellationAbandonsPendingFrameAndReleasesEngine()
    {
        using var scheduler = new ManualOwnerScheduler();
        using var cts = new CancellationTokenSource();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        engine.SetValue("host", CreateDeferredStringHost(engine, scheduler, requests));

        var task = engine.EvaluateWithHostContinuationsAsync(
            "host('cancel');",
            scheduler,
            static (_, value) => value.AsString(),
            cancellationToken: cts.Token);

        Assert.Single(requests);
        cts.Cancel();
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        Assert.True(task.IsCanceled);
        Assert.Equal(2, engine.Evaluate("1 + 1").AsNumber());

        var postsBeforeLateCompletion = scheduler.PostCount;
        requests.Dequeue().Completion.TrySetResult("late");
        Assert.False(SpinWait.SpinUntil(
            () => scheduler.PostCount != postsBeforeLateCompletion,
            TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public void EngineApisAreRejectedWhileRunIsSuspended()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        engine.SetValue("host", CreateDeferredStringHost(engine, scheduler, requests));

        var task = engine.EvaluateWithHostContinuationsAsync(
            "globalThis.marker = 42; host('pause'); marker;",
            scheduler,
            static (_, value) => value.AsNumber());

        var ownerError = Assert.Throws<InvalidOperationException>(() => engine.GetValue("marker"));
        Assert.Contains("suspended", ownerError.Message, StringComparison.OrdinalIgnoreCase);

        var backgroundError = Task.Run(() =>
            Assert.Throws<InvalidOperationException>(() => engine.GetValue("marker")))
            .GetAwaiter().GetResult();
        Assert.Contains("owner", backgroundError.Message, StringComparison.OrdinalIgnoreCase);

        CompleteNext(requests, "host", "pause", "ok");
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        Assert.Equal(42, task.GetAwaiter().GetResult());
        Assert.Equal(42, engine.GetValue("marker").AsNumber());
    }

    [Fact]
    public void DisposeFaultsPendingRunAndIgnoresLateCompletion()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        engine.SetValue("host", CreateDeferredStringHost(engine, scheduler, requests));

        var task = engine.EvaluateWithHostContinuationsAsync(
            "host('dispose');",
            scheduler,
            static (_, value) => value.AsString());
        var pending = Dequeue(requests, "host", "dispose");

        engine.Dispose();
        Assert.Throws<ObjectDisposedException>(() => task.GetAwaiter().GetResult());

        var posts = scheduler.PostCount;
        pending.Completion.TrySetResult("late");
        Assert.False(SpinWait.SpinUntil(
            () => scheduler.PostCount != posts,
            TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public void RejectsInlineScheduler()
    {
        var scheduler = new InlineOwnerScheduler();
        var engine = new Engine();
        var host = engine.Advanced.CreateHostContinuationFunction(
            "host",
            static (_, _, _) => new ValueTask<object?>("ok"),
            resultConverter: static (_, value) => JsString.Create((string) value!));
        engine.SetValue("host", host);

        var task = engine.EvaluateWithHostContinuationsAsync(
            "host();",
            scheduler,
            static (_, value) => value.AsString());

        var exception = Assert.Throws<InvalidOperationException>(() => task.GetAwaiter().GetResult());
        Assert.Contains("inline", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WrongThreadSchedulerFaultsWithoutExecutingJavaScriptThere()
    {
        using var scheduler = new WrongThreadScheduler();
        var engine = new Engine();
        var afterHost = 0;
        engine.SetValue("mark", new Action(() => afterHost++));
        var host = engine.Advanced.CreateHostContinuationFunction(
            "host",
            static (_, _, _) => new ValueTask<object?>("ok"),
            resultConverter: static (_, value) => JsString.Create((string) value!));
        engine.SetValue("host", host);

        var task = engine.EvaluateWithHostContinuationsAsync(
            "host(); mark();",
            scheduler,
            static (_, value) => value.AsString());

        Assert.True(SpinWait.SpinUntil(() => task.IsCompleted, TestTimeout));
        var exception = Assert.Throws<InvalidOperationException>(() => task.GetAwaiter().GetResult());
        Assert.Contains("owner", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, afterHost);

        // Wrong-thread delivery intentionally quarantines the Engine until the real owner disposes it.
        engine.Dispose();
    }

    [Theory]
    [InlineData("eval(\"host('x')\")", "eval")]
    [InlineData("const indirect = eval; indirect(\"host('x')\")", "eval")]
    [InlineData("[1].map(() => host('x'))", "direct synchronous call chain")]
    [InlineData("const result = [1].map(host); Array.isArray(result);", "direct synchronous call chain")]
    [InlineData("host.call(null)", "direct synchronous call chain")]
    [InlineData("host.apply(null, [])", "direct synchronous call chain")]
    [InlineData("host.bind(null)()", "direct synchronous call chain")]
    [InlineData("Reflect.apply(host, null, [])", "direct synchronous call chain")]
    [InlineData("function f(){ return host('x'); } f.call(null)", "direct synchronous call chain")]
    [InlineData("class X { constructor(){ this.x = host('x'); } } new X()", "direct synchronous call chain")]
    public void RejectsUnauditedNativeBoundaries(string script, string messagePart)
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var calls = 0;
        var host = engine.Advanced.CreateHostContinuationFunction(
            "host",
            (_, _, _) =>
            {
                calls++;
                return new ValueTask<object?>("unexpected");
            });
        engine.SetValue("host", host);

        var task = engine.EvaluateWithHostContinuationsAsync(
            script,
            scheduler,
            static (_, value) => value.ToString());

        Assert.True(task.IsCompleted);
        var exception = Assert.Throws<JavaScriptException>(() => task.GetAwaiter().GetResult());
        Assert.Contains(messagePart, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, calls);
        Assert.Equal(2, engine.Evaluate("1 + 1").AsNumber());
    }

    [Theory]
    [InlineData("[1].map(host)", false)]
    [InlineData("[1].map(host)", true)]
    [InlineData("host.call(null)", false)]
    [InlineData("host.call(null)", true)]
    [InlineData("host.apply(null, [])", false)]
    [InlineData("host.apply(null, [])", true)]
    [InlineData("host.bind(null)()", false)]
    [InlineData("host.bind(null)()", true)]
    [InlineData("Reflect.apply(host, null, [])", false)]
    [InlineData("Reflect.apply(host, null, [])", true)]
    public void NativeBoundaryRejectionIsCatchableBeforeGenericHostSideEffects(string expression, bool completeSynchronously)
    {
        using var scheduler = new ManualOwnerScheduler();
        using var engine = new Engine();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshots = 0;
        var operations = 0;
        var conversions = 0;
        engine.SetValue("host", engine.Advanced.CreateHostContinuationFunction<int, string>(
            "host",
            (_, _) => ++snapshots,
            (_, _) =>
            {
                operations++;
                return completeSynchronously ? ValueTask.FromResult("ok") : new ValueTask<string>(pending.Task);
            },
            (_, value) =>
            {
                conversions++;
                return JsString.Create(value);
            }));

        var task = engine.EvaluateWithHostContinuationsAsync(
            $"let caught = false; try {{ {expression}; }} catch (e) {{ caught = e instanceof Error; }} caught;",
            scheduler,
            static (_, value) => value.AsBoolean());

        Assert.True(task.IsCompleted);
        Assert.True(task.GetAwaiter().GetResult());
        Assert.Equal(0, snapshots);
        Assert.Equal(0, operations);
        Assert.Equal(0, conversions);
        Assert.Equal(0, scheduler.PostCount);

        var direct = engine.EvaluateWithHostContinuationsAsync("host();", scheduler, static (_, value) => value.AsString());
        Assert.False(direct.IsCompleted);
        pending.SetResult("ok");
        scheduler.RunUntil(() => direct.IsCompleted, TestTimeout);

        Assert.Equal("ok", direct.GetAwaiter().GetResult());
        Assert.Equal(1, snapshots);
        Assert.Equal(1, operations);
        Assert.Equal(1, conversions);
    }

    [Fact]
    public void RejectsSuspensionDuringParameterInitializationBeforeStartingOperation()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        engine.SetValue("host", CreateDeferredStringHost(engine, scheduler, requests));

        var task = engine.EvaluateWithHostContinuationsAsync(
            "function f(value = host('default')) { return value; } f();",
            scheduler,
            static (_, value) => value.AsString());

        Assert.True(task.IsCompleted);
        var exception = Assert.Throws<JavaScriptException>(() => task.GetAwaiter().GetResult());
        Assert.Contains("initializing function parameters", exception.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Empty(requests);
        Assert.Equal(0, scheduler.PostCount);
        Assert.Equal(2, engine.Evaluate("1 + 1").AsNumber());
    }

    [Fact]
    public void DefaultResultConverterRejectsJsValueFromBackgroundContract()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var host = engine.Advanced.CreateHostContinuationFunction(
            "host",
            static (_, _, _) => new ValueTask<object?>((object) JsString.Create("not-clr-data")));
        engine.SetValue("host", host);

        var task = engine.EvaluateWithHostContinuationsAsync(
            "host();",
            scheduler,
            static (_, value) => value.AsString());
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);

        var exception = Assert.Throws<InvalidOperationException>(() => task.GetAwaiter().GetResult());
        Assert.Contains("CLR data", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("'use strict'; host(); let strict = false; try { missing = 1; } catch (e) { strict = e instanceof ReferenceError; } strict;")]
    [InlineData("function outer() { 'use strict'; function inner() { host(); return this; } return inner() === undefined; } outer();")]
    [InlineData("'use strict'; const arrow = () => { host(); return (() => this)(); }; arrow() === globalThis;")]
    public void StrictExecutionContextSurvivesHostSuspension(string script)
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        engine.SetValue("host", engine.Advanced.CreateHostContinuationFunction(
            "host", static (_, _, _) => new ValueTask<object?>((object?) null)));

        var task = engine.EvaluateWithHostContinuationsAsync(
            script, scheduler, static (_, value) => value.AsBoolean());
        Assert.False(task.IsCompleted);
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        Assert.True(task.GetAwaiter().GetResult());
    }

    [Fact]
    public void NewOwnerApisRejectSuspendedHostContinuation()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        engine.SetValue("host", engine.Advanced.CreateHostContinuationFunction(
            "host", static (_, _, _) => new ValueTask<object?>(42)));
        engine.Modules.Add("other", "export const value = 1;");
        var global = engine.Global;
        var snapshot = engine.Advanced.CaptureGlobalSnapshot();
        var task = engine.EvaluateWithHostContinuationsAsync(
            "host();", scheduler, static (_, value) => value.AsNumber());
        Assert.False(task.IsCompleted);

        Assert.Throws<InvalidOperationException>(() => engine.Advanced.CaptureGlobalSnapshot());
        Assert.Throws<InvalidOperationException>(() => engine.Advanced.RestoreGlobalSnapshot(snapshot));
        var called = false;
        Assert.Throws<InvalidOperationException>(() => engine.Advanced.WithRestoredGlobals(snapshot, () => called = true));
        Assert.False(called);
        Assert.Throws<InvalidOperationException>(() => engine.Advanced.AddLazyGlobal("value", static _ => JsValue.Undefined));
        Assert.Throws<InvalidOperationException>(() => engine.Advanced.AddLazyGlobal("value", 1, static (_, _) => JsValue.Undefined));
        Assert.Throws<InvalidOperationException>(() => engine.Advanced.GetObjectRepresentation(global));
        Assert.Throws<InvalidOperationException>(() => engine.Advanced.HasSharedShape(global));
        Assert.Throws<InvalidOperationException>(() => engine.Advanced.GetPropertyAccessSemantics(global));
        Assert.Throws<InvalidOperationException>(() => engine.Advanced.GetInteropConversionDiagnostics());
        Assert.Throws<InvalidOperationException>(() => { _ = engine.Advanced.HostDefined; });
        Assert.Throws<InvalidOperationException>(() => { engine.Advanced.HostDefined = new object(); });
        Assert.Throws<InvalidOperationException>(() => engine.Modules.StartImport("other"));
        var import = engine.Modules.ImportAsync("other");
        Assert.True(import.IsFaulted);
        Assert.Throws<InvalidOperationException>(() => import.GetAwaiter().GetResult());

        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        Assert.Equal(42, task.GetAwaiter().GetResult());
        engine.Advanced.RestoreGlobalSnapshot(snapshot);
        Assert.Equal(2, engine.Evaluate("1 + 1").AsNumber());
    }

    [Fact]
    public void RejectsNestedStartWithoutDisturbingTheOuterEvaluation()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        engine.SetValue("start", new Action(() =>
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
            {
                _ = engine.EvaluateWithHostContinuationsAsync("1", scheduler);
            });
            Assert.Contains("active Engine evaluation", error.Message);
        }));

        Assert.Equal(42, engine.Evaluate("function outer() { start(); return 42; } outer();").AsNumber());
        Assert.False(engine.IsEvaluationInProgress);
        Assert.Equal(2, engine.Evaluate("1 + 1").AsNumber());
    }

    [Fact]
    public void HostTagSuspendsAndKeepsTemplateObjectIdentity()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var templates = new List<JsValue>();
        var receivers = new List<JsValue>();
        var query = engine.Advanced.CreateHostContinuationFunction<string, string>(
            "query",
            (thisObject, arguments) =>
            {
                templates.Add(arguments[0]);
                receivers.Add(thisObject);
                var strings = (JsArray) arguments[0];
                return strings[0].AsString() + "?" + strings[1].AsString() + "|" + arguments[1];
            },
            static (request, _) => new ValueTask<string>("rows(" + request + ")"),
            static (_, result) => JsString.Create(result));
        engine.SetValue("query", query);

        var task = engine.EvaluateWithHostContinuationsAsync(
            """
            const db = { query };
            let effects = 0;
            function run(value) { return db.query`n >= ${(effects++, value)} end`; }
            const results = [];
            for (let i = 1; i <= 2; i++) results.push(run(i));
            results.join(',') + ':' + effects;
            """,
            scheduler,
            static (_, value) => value.AsString());

        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);

        Assert.Equal("rows(n >= ? end|1),rows(n >= ? end|2):2", task.GetAwaiter().GetResult());
        Assert.Equal(2, templates.Count);
        Assert.Same(templates[0], templates[1]);
        var db = engine.Evaluate("db");
        Assert.All(receivers, receiver => Assert.Same(db, receiver));
    }

    [Fact]
    public void SuspendedInterpolationThenSuspendingTagResumeWithoutReplay()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        engine.SetValue("host", CreateDeferredStringHost(engine, scheduler, requests));
        engine.SetValue("tag", engine.Advanced.CreateHostContinuationFunction(
            "tag",
            (_, arguments, _) =>
            {
                var strings = (JsArray) arguments[0];
                var text = string.Join(",", strings.Select(static value => value.AsString()));
                var request = new PendingRequest("tag", text + "|" + arguments[1] + "|" + arguments[2]);
                requests.Enqueue(request);
                return new ValueTask<object?>(request.Completion.Task);
            },
            resultConverter: static (_, value) => JsString.Create((string) value!)));

        var task = engine.EvaluateWithHostContinuationsAsync(
            """
            let tagGets = 0;
            let effects = 0;
            const holder = { get tag() { tagGets++; return tag; } };
            function wrap(strings, value) { return host('wrap:' + value) + strings[0]; }
            let direct = holder.tag`a${effects++}b${host('x')}c`;
            let nested = wrap`!${effects++}`;
            direct + ':' + nested + ':' + tagGets + ':' + effects;
            """,
            scheduler,
            static (_, value) => value.AsString());

        CompleteNext(requests, "host", "x", "X");
        scheduler.RunUntil(() => task.IsCompleted || requests.Count == 1, TestTimeout);
        CompleteNext(requests, "tag", "a,b,c|0|X", "tagged");
        scheduler.RunUntil(() => task.IsCompleted || requests.Count == 1, TestTimeout);
        CompleteNext(requests, "host", "wrap:1", "W");
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);

        Assert.Equal("tagged:W!:1:2", task.GetAwaiter().GetResult());
        Assert.Empty(requests);
    }

    [Fact]
    public void RequestSnapshotTypeErrorReachesScriptUnchanged()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var operations = 0;
        engine.SetValue("batch", engine.Advanced.CreateHostContinuationFunction<int, int>(
            "batch",
            (_, _) => throw new JavaScriptException(engine.Intrinsics.TypeError, "batch requires a non-empty array of statements."),
            (request, _) =>
            {
                operations++;
                return new ValueTask<int>(request);
            },
            static (_, result) => JsNumber.Create(result)));

        var task = engine.EvaluateWithHostContinuationsAsync(
            "try { batch([]); 'no error'; } catch (e) { (e instanceof TypeError) + ':' + e.message; }",
            scheduler,
            static (_, value) => value.AsString());

        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);

        Assert.Equal("true:batch requires a non-empty array of statements.", task.GetAwaiter().GetResult());
        Assert.Equal(0, operations);
    }

    [Fact]
    public void HostTagIsRejectedOutsideHostContinuationRun()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        engine.SetValue("host", CreateDeferredStringHost(engine, scheduler, requests));

        var message = engine.Evaluate("try { host`x`; 'no error'; } catch (e) { e.message; }").AsString();

        Assert.Contains("direct synchronous call chain", message, StringComparison.Ordinal);
        Assert.Empty(requests);
    }

    private static HostContinuationFunction CreateDeferredStringHost(
        Engine engine,
        ManualOwnerScheduler scheduler,
        Queue<PendingRequest> requests)
    {
        return engine.Advanced.CreateHostContinuationFunction(
            "host",
            (_, arguments, _) =>
            {
                Assert.True(scheduler.CheckAccess());
                var request = new PendingRequest("host", arguments.Length == 0 ? string.Empty : arguments[0].ToString());
                requests.Enqueue(request);
                return new ValueTask<object?>(request.Completion.Task);
            },
            resultConverter: static (_, value) => value switch
            {
                int number => JsNumber.Create(number),
                double number => JsNumber.Create(number),
                string text => JsString.Create(text),
                _ => JsValue.Undefined
            });
    }

    [Fact]
    public void ImportsPreparedModuleWithoutSuspension()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var prepared = Engine.PrepareModule("export const result = 42;");
        engine.Modules.Add("entry", builder => builder.AddModule(prepared));

        var task = engine.ImportModuleWithHostContinuationsAsync(
            "entry",
            scheduler,
            static (_, ns) => ns.AsObject().Get("result").AsNumber());

        Assert.True(task.IsCompletedSuccessfully);
        Assert.Equal(42, task.GetAwaiter().GetResult());
    }

    [Fact]
    public void ModuleSynchronousHostCompletionUsesLaterOwnerTurn()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        engine.SetValue("host", engine.Advanced.CreateHostContinuationFunction(
            "host",
            static (_, _, _) => new ValueTask<object?>("ok"),
            resultConverter: static (_, value) => JsString.Create((string) value!)));
        engine.Modules.Add("entry", "export const result = host();");

        var task = engine.ImportModuleWithHostContinuationsAsync(
            "entry",
            scheduler,
            static (_, ns) => ns.AsObject().Get("result").AsString());

        Assert.False(task.IsCompleted);
        Assert.Equal(1, scheduler.PendingCount);
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        Assert.Equal("ok", task.GetAwaiter().GetResult());
    }

    [Fact]
    public void ModuleDependencyGraphSuspendsAndResumes()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        engine.SetValue("host", CreateDeferredStringHost(engine, scheduler, requests));
        engine.Modules.Add("dependency", "export const value = host('dependency');");
        engine.Modules.Add("entry", "import { value } from 'dependency'; export const result = value + ':entry';");

        var task = engine.ImportModuleWithHostContinuationsAsync(
            "entry",
            scheduler,
            static (_, ns) => ns.AsObject().Get("result").AsString());

        Assert.False(task.IsCompleted);
        CompleteNext(requests, "host", "dependency", "resolved");
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        Assert.Equal("resolved:entry", task.GetAwaiter().GetResult());
    }

    [Fact]
    public void WrapperModuleCanInvokeImportedDefaultFunctionThatSuspends()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        engine.SetValue("host", CreateDeferredStringHost(engine, scheduler, requests));
        engine.Modules.Add("workflow", "export default function run(value) { return host(value) + ':workflow'; }");
        engine.Modules.Add("entry", "import run from 'workflow'; export const result = run('request');");

        var task = engine.ImportModuleWithHostContinuationsAsync(
            "entry",
            scheduler,
            static (_, ns) => ns.AsObject().Get("result").AsString());

        CompleteNext(requests, "host", "request", "response");
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        Assert.Equal("response:workflow", task.GetAwaiter().GetResult());
    }

    [Fact]
    public void DefaultExportExpressionIsInitializedAfterSuspendedConditionalResumes()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        engine.SetValue("host", CreateDeferredStringHost(engine, scheduler, requests));
        engine.Modules.Add("workflow", "export default function run(value) { return host(value) + ':module'; }");
        engine.Modules.Add(
            "entry",
            """
            import * as workflow from 'workflow';
            const entry = workflow.default;
            export default typeof entry === 'function' ? entry('request') : undefined;
            """);

        var task = engine.ImportModuleWithHostContinuationsAsync(
            "entry",
            scheduler,
            static (_, ns) => ns.AsObject().Get("default").AsString());

        CompleteNext(requests, "host", "request", "response");
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        Assert.Equal("response:module", task.GetAwaiter().GetResult());
    }

    [Fact]
    public void ModuleRunRejectsOverlapAndCancellationIgnoresLateCompletion()
    {
        using var scheduler = new ManualOwnerScheduler();
        using var cancellation = new CancellationTokenSource();
        var engine = new Engine();
        var requests = new Queue<PendingRequest>();
        engine.SetValue("host", CreateDeferredStringHost(engine, scheduler, requests));
        engine.Modules.Add("entry", "export const result = host('request');");
        engine.Modules.Add("other", "export const result = 1;");

        var task = engine.ImportModuleWithHostContinuationsAsync(
            "entry",
            scheduler,
            static (_, ns) => ns.AsObject().Get("result").AsString(),
            cancellation.Token);

        var overlap = Assert.Throws<InvalidOperationException>(
            () => { _ = engine.ImportModuleWithHostContinuationsAsync("other", scheduler); });
        Assert.Contains("active implicit host-continuation run", overlap.Message);

        cancellation.Cancel();
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        Assert.ThrowsAny<OperationCanceledException>(() => task.GetAwaiter().GetResult());

        var postCount = scheduler.PostCount;
        CompleteNext(requests, "host", "request", "late");
        Thread.Sleep(50);
        Assert.Equal(postCount, scheduler.PostCount);
    }

    [Fact]
    public void ModuleImportRejectsTopLevelAwaitBeforeExecution()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        engine.Modules.Add("dependency", "await Promise.resolve(); export const value = 1;");
        engine.Modules.Add("entry", "import { value } from 'dependency'; export { value };");

        var exception = Assert.Throws<NotSupportedException>(
            () => { _ = engine.ImportModuleWithHostContinuationsAsync("entry", scheduler); });

        Assert.Contains("Top-level await", exception.Message);
    }

    private static void CompleteNext(
        Queue<PendingRequest> requests,
        string expectedName,
        string expectedArgument,
        object? result)
    {
        var request = Dequeue(requests, expectedName, expectedArgument);
        request.Completion.SetResult(result);
    }

    private static PendingRequest Dequeue(
        Queue<PendingRequest> requests,
        string expectedName,
        string expectedArgument)
    {
        Assert.NotEmpty(requests);
        var request = requests.Dequeue();
        Assert.Equal(expectedName, request.Name);
        Assert.Equal(expectedArgument, request.Argument);
        return request;
    }

    private sealed record ResourceResult(string Content);

    private sealed class PendingRequest
    {
        public PendingRequest(string name, string argument)
        {
            Name = name;
            Argument = argument;
        }

        public string Name { get; }
        public string Argument { get; }
        public TaskCompletionSource<object?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ManualOwnerScheduler : IHostContinuationScheduler, IDisposable
    {
        private readonly ConcurrentQueue<Action> _callbacks = new();
        private readonly AutoResetEvent _posted = new(false);
        private int _postCount;

        public ManualOwnerScheduler()
        {
            OwnerThreadId = Environment.CurrentManagedThreadId;
        }

        public int OwnerThreadId { get; }
        public int PostCount => Volatile.Read(ref _postCount);
        public int PendingCount => _callbacks.Count;
        public bool CheckAccess() => Environment.CurrentManagedThreadId == OwnerThreadId;

        public void Post(Action callback)
        {
            ArgumentNullException.ThrowIfNull(callback);
            _callbacks.Enqueue(callback);
            Interlocked.Increment(ref _postCount);
            _posted.Set();
        }

        public void RunUntil(Func<bool> condition, TimeSpan timeout)
        {
            Assert.True(CheckAccess());
            var deadline = DateTime.UtcNow + timeout;
            while (!condition())
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    throw new TimeoutException("Timed out while driving the owner-thread scheduler.");
                }

                if (!_callbacks.TryDequeue(out var callback))
                {
                    _posted.WaitOne(remaining > TimeSpan.FromMilliseconds(100)
                        ? TimeSpan.FromMilliseconds(100)
                        : remaining);
                    continue;
                }

                callback();
            }
        }

        public void Dispose() => _posted.Dispose();
    }

    private sealed class InlineOwnerScheduler : IHostContinuationScheduler
    {
        private readonly int _ownerThreadId = Environment.CurrentManagedThreadId;
        public bool CheckAccess() => Environment.CurrentManagedThreadId == _ownerThreadId;
        public void Post(Action callback) => callback();
    }

    private sealed class WrongThreadScheduler : IHostContinuationScheduler, IDisposable
    {
        private readonly int _ownerThreadId = Environment.CurrentManagedThreadId;
        private readonly CancellationTokenSource _dispose = new();

        public bool CheckAccess() => Environment.CurrentManagedThreadId == _ownerThreadId;

        public void Post(Action callback)
        {
            _ = Task.Run(callback, _dispose.Token);
        }

        public void Dispose() => _dispose.Dispose();
    }
}
