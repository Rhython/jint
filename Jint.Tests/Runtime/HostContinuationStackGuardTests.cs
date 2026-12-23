#nullable enable
#pragma warning disable xUnit1031

using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Continuations;

namespace Jint.Tests.Runtime;

/// <summary>
/// 宿主 continuation 调用链上的无限递归必须以异常结束。这里的回归表现为测试进程直接退出，而不是断言失败。
/// </summary>
public sealed class HostContinuationStackGuardTests
{
    private const int SmallStack = 1024 * 1024;

    private const string Cycle = """
        function g0(n) { const r = g1(n + 1); return r + 1; }
        function g1(n) { try { return g2(n + 1) + 1; } catch (e) { throw e; } }
        function g2(n) { return Math.max(1, g3(n + 1)); }
        function g3(n) { return g4(...[n + 1]) + 1; }
        function g4(n) { for (const x of [n]) { return g5(x + 1) + 1; } }
        function g5(n) { return [g6(n + 1)].length; }
        function g6(n) { const r = g7(g8(n + 1)); return r + 1; }
        function g7(n) { return n; }
        function g8(n) { try { return g9(n + 1) + 1; } finally { n = 0; } }
        function g9(n) { return tag`${g0(n + 1)}` + 1; }
        function tag(s, v) { return v; }
        """;

    public static TheoryData<string, string> Recursions => new()
    {
        { "self", "function g0(n) { const r = g0(n + 1); return r + 1; }" },
        { "arguments", "function g0(n) { return Math.max(1, g0(g0(n + 1))) + 1; }" },
        { "cycle", Cycle },
    };

    [Theory]
    [MemberData(nameof(Recursions))]
    public void UnboundedRecursionThrowsARangeError(string route, string script)
    {
        _ = route;
        foreach (var suspendFirst in new[] { false, true })
        {
            DedicatedThread.Run(
                () =>
                {
                    var (engine, run) = Create(script, suspendFirst, static _ => { });
                    for (var round = 0; round < 3; round++)
                    {
                        var exception = Assert.Throws<JavaScriptException>(() => run("return g0(0);"));
                        Assert.Equal("Maximum call stack size exceeded", exception.Message);
                        AssertUsable(engine, run);
                    }

                    Assert.Equal("RangeError", run("try { g0(0); } catch (e) { return e.name; }").AsString());
                    AssertUsable(engine, run);
                },
                maxStackSize: SmallStack);
        }
    }

    /// <summary>上限按函数定义计数，互调的函数越多总深度越大；超限异常展开时不能再逐层占用栈。</summary>
    [Fact]
    public void RecursionLimitOverACycleUnwindsWithoutExhaustingTheStack()
    {
        foreach (var suspendFirst in new[] { false, true })
        {
            DedicatedThread.Run(() =>
            {
                var (engine, run) = Create(Cycle, suspendFirst, static options => options.LimitRecursion(128));
                Assert.Throws<RecursionDepthOverflowException>(() => run("return g0(0);"));
                AssertUsable(engine, run);
            });
        }
    }

    private static void AssertUsable(Engine engine, Func<string, JsValue> run)
    {
        Assert.Equal(0, engine.CallStack.Count);
        Assert.Empty(engine.HostContinuationRuns);
        Assert.Equal(3, run("return Math.max(1, ((a, b) => a + b)(1, 2));").AsNumber());
    }

    private static (Engine Engine, Func<string, JsValue> Run) Create(string script, bool suspendFirst, Action<Options> configure)
    {
        var engine = new Engine(options =>
        {
            options.Constraints.StackOverflowGuard = true;
            configure(options);
        });
        var scheduler = new QueueScheduler();
        TaskCompletionSource<object?>? pending = null;
        engine.SetValue("wait", engine.Advanced.CreateHostContinuationFunction("wait", (_, _, _) =>
        {
            pending = new TaskCompletionSource<object?>();
            return new ValueTask<object?>(pending.Task);
        }, resultConverter: static (_, _) => JsValue.Undefined));
        engine.Execute(script);

        return (engine, body =>
        {
            var function = engine.Evaluate($"(function() {{ {(suspendFirst ? "wait(); " : "")}{body} }})");
            var task = engine.InvokeWithHostContinuationsAsync(function, JsValue.Undefined, [], scheduler, static (_, value) => value);
            if (suspendFirst)
            {
                Assert.False(task.IsCompleted);
                pending!.SetResult(null);
            }

            scheduler.RunUntilCompleted(task);
            return task.GetAwaiter().GetResult();
        });
    }

    private sealed class QueueScheduler : IHostContinuationScheduler
    {
        private readonly int _owner = Environment.CurrentManagedThreadId;
        private readonly System.Collections.Concurrent.BlockingCollection<Action> _callbacks = new();

        public bool CheckAccess() => Environment.CurrentManagedThreadId == _owner;
        public void Post(Action callback) => _callbacks.Add(callback);

        public void RunUntilCompleted(Task task)
        {
            // 返回给宿主的 Task 在线程池上完成，最后一个回调执行完时可能还未标记完成。
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!task.IsCompleted)
            {
                Assert.True(DateTime.UtcNow < deadline);
                if (_callbacks.TryTake(out var callback, millisecondsTimeout: 10))
                {
                    callback();
                }
            }
        }
    }
}
