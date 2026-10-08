#nullable enable
// These tests synchronously drive a single-thread owner scheduler and only block after the
// continuation task has completed.
#pragma warning disable xUnit1031

using System.Collections.Concurrent;
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Continuations;

namespace Jint.Tests.Runtime;

public sealed class HostContinuationModuleFailureTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void SuccessfulModuleEvaluationRemainsCached()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        engine.SetValue("executions", 0);
        engine.Modules.Add("entry", "executions++; export const result = 42;");

        Assert.Equal(42, ImportNumber(engine, scheduler, "entry", "result"));
        Assert.Equal(42, ImportNumber(engine, scheduler, "entry", "result"));
        Assert.Equal(1, engine.GetValue("executions").AsNumber());
    }

    [Fact]
    public void SuspendedModuleStillResumesNormally()
    {
        using var scheduler = new ManualOwnerScheduler();
        var completion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new Engine();
        engine.SetValue("host", engine.Advanced.CreateHostContinuationFunction(
            "host",
            (_, _, _) => new ValueTask<object?>(completion.Task),
            resultConverter: static (_, value) => JsString.Create((string) value!)));
        engine.Modules.Add("entry", "export const result = host();");

        var task = engine.ImportModuleWithHostContinuationsAsync(
            "entry",
            scheduler,
            static (_, ns) => ns.AsObject().Get("result").AsString());

        Assert.False(task.IsCompleted);
        completion.SetResult("resumed");
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        Assert.Equal("resumed", task.GetAwaiter().GetResult());
    }

    [Fact]
    public void EntryThrowIsCachedAcrossImports()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        engine.SetValue("executions", 0);
        engine.Modules.Add("entry", "executions++; throw new Error('entry failed');");

        Assert.Equal("entry failed", ImportJavaScriptError(engine, scheduler, "entry").Message);
        Assert.Equal("entry failed", ImportJavaScriptError(engine, scheduler, "entry").Message);
        Assert.Equal(1, engine.GetValue("executions").AsNumber());
    }

    [Fact]
    public void DependencyThrowIsCachedForDependencyAndEntry()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        engine.SetValue("executions", 0);
        engine.Modules.Add("dependency", "executions++; throw new Error('dependency failed');");
        engine.Modules.Add("entry", "import 'dependency'; export const unreachable = 1;");

        Assert.Equal("dependency failed", ImportJavaScriptError(engine, scheduler, "entry").Message);
        Assert.Equal("dependency failed", ImportJavaScriptError(engine, scheduler, "entry").Message);
        Assert.Equal("dependency failed", ImportJavaScriptError(engine, scheduler, "dependency").Message);
        Assert.Equal(1, engine.GetValue("executions").AsNumber());
    }

    [Fact]
    public void CyclicGraphFailureIsCachedForEveryActiveMember()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        engine.SetValue("executions", 0);
        engine.Modules.Add("a", "import 'b'; executions++; export const a = 1;");
        engine.Modules.Add("b", "import 'a'; executions++; throw new Error('cycle failed');");

        Assert.Equal("cycle failed", ImportJavaScriptError(engine, scheduler, "a").Message);
        Assert.Equal("cycle failed", ImportJavaScriptError(engine, scheduler, "a").Message);
        Assert.Equal("cycle failed", ImportJavaScriptError(engine, scheduler, "b").Message);
        Assert.Equal(1, engine.GetValue("executions").AsNumber());
    }

    [Fact]
    public void ConstraintFailureIsCachedAndLeavesEngineUsable()
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine(options => options.MaxStatements(1));
        engine.Modules.Add("entry", "globalThis.first = 1; globalThis.second = 2; export const result = 3;");

        Assert.Throws<StatementsCountOverflowException>(() => Import(engine, scheduler, "entry"));
        Assert.Equal(2, engine.Evaluate("1 + 1").AsNumber());
        Assert.Throws<StatementsCountOverflowException>(() => Import(engine, scheduler, "entry"));
    }

    [Fact]
    public void DirectClrFailureIsCachedAndLeavesEngineUsable()
    {
        using var scheduler = new ManualOwnerScheduler();
        var executions = 0;
        var engine = new Engine();
        engine.SetValue("fail", new Action(() =>
        {
            executions++;
            throw new InvalidOperationException("host failed");
        }));
        engine.Modules.Add("entry", "fail(); export const unreachable = 1;");

        Assert.Equal("host failed", Assert.Throws<InvalidOperationException>(() => Import(engine, scheduler, "entry")).Message);
        Assert.Equal(2, engine.Evaluate("1 + 1").AsNumber());
        Assert.Equal("host failed", Assert.Throws<InvalidOperationException>(() => Import(engine, scheduler, "entry")).Message);
        Assert.Equal(1, executions);
    }

    [Theory]
    [InlineData("javascript")]
    [InlineData("host")]
    [InlineData("clr")]
    [InlineData("constraint")]
    public void FailureAfterSuspensionLeavesTheBaseContextIntact(string failureKind)
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine(options => options.MaxStatements(20));
        var hostFailure = new InvalidOperationException("host failed after suspension");
        var hostCalls = 0;
        engine.SetValue("host", engine.Advanced.CreateHostContinuationFunction(
            "host", (_, _, _) =>
            {
                hostCalls++;
                return failureKind == "host"
                    ? ValueTask.FromException<object?>(hostFailure)
                    : new ValueTask<object?>(42);
            }));
        engine.SetValue("fail", new Action(() => throw hostFailure));
        engine.Modules.Add("entry", failureKind switch
        {
            "constraint" => "host(); while (true) {}",
            "clr" => "host(); fail();",
            _ => "host(); throw new Error('after suspension');"
        });

        var task = engine.ImportModuleWithHostContinuationsAsync("entry", scheduler);
        Assert.False(task.IsCompleted);
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        var error = Record.Exception(() => task.GetAwaiter().GetResult());
        if (failureKind == "javascript")
        {
            Assert.Equal("after suspension", Assert.IsType<JavaScriptException>(error).Message);
        }
        else if (failureKind == "host")
        {
            // 异步 host operation 沿用 Throw.FromClrException 的 JS Error 语义。
            Assert.Equal(hostFailure.Message, Assert.IsType<JavaScriptException>(error).Message);
        }
        else if (failureKind == "clr")
        {
            Assert.Same(hostFailure, error);
        }
        else
        {
            Assert.IsType<StatementsCountOverflowException>(error);
        }

        Assert.Equal(2, engine.Evaluate("1 + 1").AsNumber());
        Assert.False(engine.IsEvaluationInProgress);
        Assert.NotNull(error);
        var repeated = Record.Exception(() => Import(engine, scheduler, "entry"));
        Assert.NotNull(repeated);
        Assert.Equal(error.GetType(), repeated.GetType());
        Assert.Equal(error.Message, repeated.Message);
        repeated = Record.Exception(() => engine.Modules.Import("entry"));
        Assert.NotNull(repeated);
        Assert.Equal(error.GetType(), repeated.GetType());
        Assert.Equal(error.Message, repeated.Message);
        Assert.Equal(1, hostCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AbruptHostFailureIsSharedAcrossEntryPointsAndParents(bool cyclic, bool constrained)
    {
        using var scheduler = new ManualOwnerScheduler();
        Exception failure = constrained
            ? new StatementsCountOverflowException()
            : new InvalidOperationException("original CLR failure");
        var constraint = new ArmedFailureConstraint(failure);
        var engine = new Engine(options => options.Constraint(constraint));
        var executions = 0;
        engine.SetValue("fail", new Action(() =>
        {
            executions++;
            if (constrained)
            {
                constraint.Armed = true;
            }
            else
            {
                throw failure;
            }
        }));
        engine.Modules.Add("bad", cyclic
            ? "import 'member'; fail(); export const x = 1;"
            : "fail(); export const x = 1;");
        if (cyclic)
        {
            engine.Modules.Add("member", "import 'bad'; export const member = 1;");
        }

        Assert.Same(failure, Record.Exception(() => Import(engine, scheduler, "bad")));
        constraint.Armed = false;
        Assert.Same(failure, Record.Exception(() => engine.Modules.Import("bad")));
        Assert.Same(failure, Record.Exception(() => Import(engine, scheduler, "bad")));
        if (cyclic)
        {
            Assert.Same(failure, Record.Exception(() => engine.Modules.Import("member")));
            Assert.Same(failure, Record.Exception(() => Import(engine, scheduler, "member")));
        }

        engine.Modules.Add("ordinaryParent", "import 'bad'; export const y = 2;");
        Assert.Same(failure, Record.Exception(() => engine.Modules.Import("ordinaryParent")));
        Assert.Same(failure, Record.Exception(() => engine.Modules.Import("ordinaryParent")));
        Assert.Same(failure, Record.Exception(() => Import(engine, scheduler, "ordinaryParent")));
        engine.Modules.Add("continuationParent", "import 'bad'; export const y = 2;");
        Assert.Same(failure, Record.Exception(() => Import(engine, scheduler, "continuationParent")));
        Assert.Same(failure, Record.Exception(() => engine.Modules.Import("continuationParent")));
        Assert.Equal(1, executions);
        Assert.Equal(2, engine.Evaluate("1 + 1").AsNumber());
    }

    [Theory]
    [InlineData(1, "a", 1)]
    [InlineData(1, "a", 3)]
    [InlineData(2, "a", 1)]
    [InlineData(2, "b", 1)]
    [InlineData(2, "a", 3)]
    [InlineData(2, "b", 3)]
    [InlineData(3, "a", 2)]
    [InlineData(3, "b", 2)]
    [InlineData(3, "c", 2)]
    [InlineData(2, "*", 2)]
    [InlineData(3, "*", 2)]
    public void CyclicBodiesExecuteOnceAcrossHostSuspensions(int memberCount, string suspendedMember, int suspensionCount)
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine();
        var members = new[] { "a", "b", "c" }.Take(memberCount).ToArray();
        var effects = new Dictionary<string, int>();
        var hostCalls = 0;
        engine.SetValue("mark", new Action<string>(key =>
            effects[key] = effects.GetValueOrDefault(key) + 1));
        engine.SetValue("host", engine.Advanced.CreateHostContinuationFunction(
            "host", (_, arguments, _) =>
            {
                hostCalls++;
                return new ValueTask<object?>(arguments[0].AsString());
            }));
        for (var i = 0; i < members.Length; i++)
        {
            var name = members[i];
            var next = members[(i + 1) % members.Length];
            var value = (name == suspendedMember || suspendedMember == "*")
                ? string.Join(" + ':' + ", Enumerable.Range(0, suspensionCount).Select(n => $"host('{name}-{n}')"))
                : $"'{name}-value'";
            engine.Modules.Add(name,
                $"import '{next}'; mark('{name}-before'); export const {name} = {value}; mark('{name}-after');");
        }

        var task = engine.ImportModuleWithHostContinuationsAsync("a", scheduler);
        Assert.False(task.IsCompleted);
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        _ = task.GetAwaiter().GetResult();
        Assert.Equal(suspensionCount * (suspendedMember == "*" ? memberCount : 1), hostCalls);
        foreach (var name in members)
        {
            Assert.Equal(1, effects[name + "-before"]);
            Assert.Equal(1, effects[name + "-after"]);
            var expected = (name == suspendedMember || suspendedMember == "*")
                ? string.Join(":", Enumerable.Range(0, suspensionCount).Select(n => $"{name}-{n}"))
                : name + "-value";
            Assert.Equal(expected, engine.Modules.Import(name).Get(name).AsString());
            Assert.Equal(expected, Import(engine, scheduler, name, (_, ns) => ns.AsObject().Get(name).AsString()));
        }
        Assert.Equal(memberCount * 2, effects.Count);
        Assert.Equal(suspensionCount * (suspendedMember == "*" ? memberCount : 1), hostCalls);
        Assert.Equal(2, engine.Evaluate("1 + 1").AsNumber());
    }

    [Theory]
    [InlineData("a", "javascript")]
    [InlineData("b", "javascript")]
    [InlineData("a", "clr")]
    [InlineData("b", "clr")]
    [InlineData("a", "constraint")]
    [InlineData("b", "constraint")]
    public void SuspendedCyclicFailureIsCachedForEveryMember(string failingMember, string failureKind)
    {
        using var scheduler = new ManualOwnerScheduler();
        var engine = new Engine(options => options.MaxStatements(20));
        var hostCalls = 0;
        var executions = new Dictionary<string, int>();
        engine.SetValue("mark", new Action<string>(name =>
            executions[name] = executions.GetValueOrDefault(name) + 1));
        engine.SetValue("host", engine.Advanced.CreateHostContinuationFunction("host", (_, _, _) =>
        {
            hostCalls++;
            return new ValueTask<object?>(42);
        }));
        var hostFailure = new InvalidOperationException("suspended cycle failure");
        engine.SetValue("fail", new Action(() => throw hostFailure));
        foreach (var member in new[] { "a", "b" })
        {
            var next = member == "a" ? "b" : "a";
            var body = member == failingMember
                ? failureKind switch
                {
                    "javascript" => "host(); throw new Error('suspended cycle failure');",
                    "clr" => "host(); fail();",
                    _ => "host(); while (true) {}"
                }
                : $"export const {member} = 1;";
            engine.Modules.Add(member, $"import '{next}'; mark('{member}'); {body}");
        }

        var task = engine.ImportModuleWithHostContinuationsAsync("a", scheduler);
        Assert.False(task.IsCompleted);
        scheduler.RunUntil(() => task.IsCompleted, TestTimeout);
        var error = Record.Exception(() => task.GetAwaiter().GetResult());
        Assert.NotNull(error);
        if (failureKind == "javascript")
        {
            Assert.Equal("suspended cycle failure", Assert.IsType<JavaScriptException>(error).Message);
        }
        else if (failureKind == "clr")
        {
            Assert.Same(hostFailure, error);
        }
        else
        {
            Assert.IsType<StatementsCountOverflowException>(error);
        }
        foreach (var member in new[] { "a", "b" })
        {
            var repeated = Record.Exception(() => engine.Modules.Import(member));
            Assert.NotNull(repeated);
            Assert.Equal(error.GetType(), repeated.GetType());
            Assert.Equal(error.Message, repeated.Message);
            repeated = Record.Exception(() => Import(engine, scheduler, member));
            Assert.NotNull(repeated);
            Assert.Equal(error.GetType(), repeated.GetType());
            Assert.Equal(error.Message, repeated.Message);
            if (failureKind != "javascript")
            {
                Assert.Same(error, repeated);
            }
        }
        engine.Modules.Add("parent", "import 'b'; export const parent = 1;");
        var parentError = Record.Exception(() => Import(engine, scheduler, "parent"));
        Assert.NotNull(parentError);
        Assert.Equal(error.GetType(), parentError.GetType());
        Assert.Equal(error.Message, parentError.Message);
        Assert.All(executions.Values, count => Assert.Equal(1, count));
        Assert.Equal(1, hostCalls);
        Assert.Equal(2, engine.Evaluate("1 + 1").AsNumber());
    }

    private sealed class ArmedFailureConstraint(Exception failure) : Constraint
    {
        internal bool Armed { get; set; }

        public override void Reset()
        {
        }

        public override void Check()
        {
            if (Armed)
            {
                throw failure;
            }
        }
    }

    private static double ImportNumber(Engine engine, IHostContinuationScheduler scheduler, string specifier, string exportName)
    {
        return Import(
            engine,
            scheduler,
            specifier,
            (_, ns) => ns.AsObject().Get(exportName).AsNumber());
    }

    private static JavaScriptException ImportJavaScriptError(Engine engine, IHostContinuationScheduler scheduler, string specifier)
    {
        return Assert.Throws<JavaScriptException>(() => Import(engine, scheduler, specifier));
    }

    private static JsValue Import(Engine engine, IHostContinuationScheduler scheduler, string specifier)
    {
        return Import(engine, scheduler, specifier, static (_, value) => value);
    }

    private static TResult Import<TResult>(
        Engine engine,
        IHostContinuationScheduler scheduler,
        string specifier,
        Func<Engine, JsValue, TResult> converter)
    {
        var task = engine.ImportModuleWithHostContinuationsAsync(specifier, scheduler, converter);
        return task.GetAwaiter().GetResult();
    }

    private sealed class ManualOwnerScheduler : IHostContinuationScheduler, IDisposable
    {
        private readonly ConcurrentQueue<Action> _callbacks = new();
        private readonly AutoResetEvent _posted = new(false);
        private readonly int _ownerThreadId = Environment.CurrentManagedThreadId;

        public bool CheckAccess() => Environment.CurrentManagedThreadId == _ownerThreadId;

        public void Post(Action callback)
        {
            _callbacks.Enqueue(callback);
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

                if (_callbacks.TryDequeue(out var callback))
                {
                    callback();
                }
                else
                {
                    _posted.WaitOne(remaining > TimeSpan.FromMilliseconds(100) ? TimeSpan.FromMilliseconds(100) : remaining);
                }
            }
        }

        public void Dispose() => _posted.Dispose();
    }
}
