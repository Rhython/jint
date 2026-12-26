// task 结果只在 owner 调度器已完成恢复之后读取。
#pragma warning disable xUnit1031

using System.Collections.Concurrent;
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Continuations;
using Jint.Runtime.Interop;

namespace Jint.Tests.PublicInterface;

public sealed class HostContinuationRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CaughtArgumentFailureDoesNotReuseThePreviousCallTarget(bool spread)
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        var requests = new List<int>();
        engine.SetValue("host", engine.Advanced.CreateHostContinuationFunction<int, string>(
            "host", static (_, args) => (int) args[0].AsNumber(),
            (request, _) =>
            {
                requests.Add(request);
                return request == 0
                    ? new ValueTask<string>(Task.FromException<string>(new InvalidOperationException("first failure")))
                    : ValueTask.FromResult("ok");
            },
            static (_, value) => JsString.Create(value)));

        var argument = spread ? "...[marker()]" : "marker()";
        var task = engine.EvaluateWithHostContinuationsAsync(
            $$"""
            var reads = 0, markers = 0;
            function marker() { markers++; return {}; }
            var targets = ['A', 'B'].map(name => ({
                name,
                get take() { reads++; return function(a, b, c) { return this.name + ':' + b; }; }
            }));
            var result = '';
            for (var i = 0; i < 2; i++) {
                try { result = targets[i].take({{argument}}, host(i), 3); }
                catch (e) {}
            }
            result + ':' + reads + ':' + markers;
            """, scheduler, static (_, value) => value.AsString());
        scheduler.RunUntil(() => task.IsCompleted);

        Assert.Equal("B:ok:2:2", task.GetAwaiter().GetResult());
        Assert.Equal([0, 1], requests);
    }

    [Theory]
    [InlineData("var", "script")]
    [InlineData("let", "script")]
    [InlineData("const", "script")]
    [InlineData("var", "function")]
    [InlineData("let", "function")]
    [InlineData("const", "function")]
    [InlineData("var", "module")]
    [InlineData("let", "module")]
    [InlineData("const", "module")]
    public void MultipleDeclaratorsResumeWithoutReplayingOrRunningAhead(string kind, string scope)
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        var requests = new List<string>();
        engine.SetValue("host", engine.Advanced.CreateHostContinuationFunction<string, string>(
            "host", static (_, args) => args[0].AsString(),
            (request, _) => { requests.Add(request); return ValueTask.FromResult(request); },
            static (_, value) => JsString.Create(value)));
        var body = $$"""
            var events = [];
            function marker(name) { events.push(name); return name; }
            {{kind}} a = marker('a'), b = host(marker('b')), c = marker('c'),
                d = host(marker('d')), e = marker('e');
            """;
        const string result = "JSON.stringify([a, b, c, d, e, events])";
        Task<string> task;
        if (scope == "module")
        {
            engine.Modules.Add("entry", body + "export const result = " + result + ";");
            task = engine.ImportModuleWithHostContinuationsAsync(
                "entry", scheduler, static (_, value) => value.AsObject().Get("result").AsString());
        }
        else
        {
            var source = scope == "function"
                ? "function run() { " + body + "return " + result + "; } run();"
                : body + result + ";";
            task = engine.EvaluateWithHostContinuationsAsync(source, scheduler, static (_, value) => value.AsString());
        }
        Assert.Equal(["b"], requests);
        scheduler.RunUntil(() => task.IsCompleted);

        Assert.Equal("[\"a\",\"b\",\"c\",\"d\",\"e\",[\"a\",\"b\",\"c\",\"d\",\"e\"]]", task.GetAwaiter().GetResult());
        Assert.Equal(["b", "d"], requests);
    }

    [Theory]
    [InlineData("var")]
    [InlineData("let")]
    [InlineData("const")]
    public void MultiDeclaratorForHeadPreservesInitializedBindings(string kind)
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        engine.SetValue("host", engine.Advanced.CreateHostContinuationFunction<int, string>(
            "host", static (_, _) => 0, static (_, _) => ValueTask.FromResult("ok"),
            static (_, value) => JsString.Create(value)));
        var task = engine.EvaluateWithHostContinuationsAsync(
            $$"""
            var events = [], result;
            function marker(n) { events.push(n); return n; }
            for ({{kind}} i = marker(0), value = host(), last = marker(1); i < 1;) {
                result = i + ':' + value + ':' + last;
                break;
            }
            result + ':' + events.join(',');
            """, scheduler, static (_, value) => value.AsString());
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.Equal("0:ok:1:0,1", task.GetAwaiter().GetResult());
    }

    [Fact]
    public void ResumedForHeadStillCreatesTheFirstIterationEnvironment()
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        engine.SetValue("host", engine.Advanced.CreateHostContinuationFunction<int, string>(
            "host", static (_, _) => 0, static (_, _) => ValueTask.FromResult("ok"),
            static (_, value) => JsString.Create(value)));
        var task = engine.EvaluateWithHostContinuationsAsync(
            "var read; for (let i = 0, capture = () => i, value = host(); i < 1;) { read = capture; i = 5; break; } String(read());",
            scheduler, static (_, value) => value.AsString());
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.Equal("0", task.GetAwaiter().GetResult());
    }

    [Theory]
    // 循环体内多次挂起，迭代器、绑定与闭包都要保留。
    [InlineData("for (const v of ['a', 'b', 'c', 'd']) { const x = ask(v); ask(x + x); } return 'end';", "end")]
    [InlineData("function quiz(q) { for (;;) { if (ask(q) === q) return ask('ok'); } } let n = 0; for (const q of ['q1', 'q2', 'q3']) { quiz(q); n++; } return n;", "3")]
    [InlineData("let s = ''; for (const v of [['a'], ['b', 'c', 'd']][ask(1)]) s += ask(v); return s;", "bcd")]
    [InlineData("let s = ''; for (const k in { a: 1, b: 2, [ask('c')]: 3 }) s += ask(k); return s;", "abc")]
    [InlineData("let s = ''; for (const [i, v] of ['x', 'y', 'z'].entries()) { s += i + ask(v); ask(i); } return s;", "0x1y2z")]
    [InlineData("let s = ''; outer: for (const a of [1, 2, 3]) { for (const b of [1, 2, 3]) { if (ask(b) === a) continue outer; if (a === 3) break outer; s += ask(a + ':' + b); } } return s;", "2:1")]
    [InlineData("const fs = []; for (let v of [1, 2, 3]) { fs.push(() => v); ask(v); v *= 10; ask(v); } return fs.map(f => f()).join();", "10,20,30")]
    [InlineData("const o = {}; let n = 0; for (o[ask('k' + n++)] of [1, 2, 3]) ask('body'); return JSON.stringify(o) + n;", "{\"k0\":1,\"k1\":2,\"k2\":3}3")]
    // 提前离开循环时，迭代器只关闭一次。
    [InlineData("for (const v of counter()) { if (ask(v) === 1) break; } for (const v of counter()) { ask(v); return 'returned'; }", "returned")]
    [InlineData("try { for (const v of counter()) { ask(v); if (v === 1) ask('body', true); } } catch (e) { return ask(e.message); }", "failed")]
    // 测试表达式与对象字面量内部挂起。
    [InlineData("let v = 1, i = 0; while (i++ < 3 && ask(ask(5))) { v++; log(v); } return v;", "4")]
    [InlineData("let i = 0; return JSON.stringify({ a: i++, b: ask('b'), c: i++, d: ask('d'), e: i++ });", "{\"a\":0,\"b\":\"b\",\"c\":1,\"d\":\"d\",\"e\":2}")]
    // 右侧失败被捕获后，同一节点的左侧再次挂起，不能取回上一轮的状态。
    [InlineData("let s = 0; for (const i of [0, 1]) { try { s += ask(10 + i) - ask(2, i === 0); } catch { s += 100; } } return s;", "109")]
    [InlineData("let s = ''; for (const i of [0, 1]) { try { s += ask('l' + i) && ask('r', i === 0); } catch { s += '!'; } } return s;", "!r")]
    [InlineData("let s = ''; for (const i of [0, 1]) { try { s += ask(0) || ask('r', i === 0); } catch { s += '!'; } } return s;", "!r")]
    [InlineData("let s = ''; for (const i of [0, 1]) { try { s += ask(null) ?? ask('r', i === 0); } catch { s += '!'; } } return s;", "!r")]
    [InlineData("let s = ''; for (const i of [0, 1]) { try { s += ask(i) ? ask('t') : ask('f', true); } catch { s += '!'; } } return s;", "!t")]
    [InlineData("const o = { k: [5, 6] }; let s = ''; for (const i of [0, 1]) { try { s += ask(o).k[ask(1, i === 0)]; } catch { s += '!'; } } return s;", "!6")]
    [InlineData("const o = {}; for (const i of [0, 1]) { try { o[ask('k' + i)] = ask('v', i === 0); } catch { } } return JSON.stringify(o);", "{\"k1\":\"v\"}")]
    [InlineData("const o = { k0: 1, k1: 2 }; for (const i of [0, 1]) { try { o[ask('k' + i)] += ask(5, i === 0); } catch { } } return JSON.stringify(o);", "{\"k0\":1,\"k1\":7}")]
    [InlineData("function P(v) { this.v = v; } let s = ''; for (const i of [0, 1]) { try { s += new (ask(P))(ask('v', i === 0)).v; } catch { s += '!'; } } return s;", "!v")]
    [InlineData("const o = { t: (q, ...v) => v.join() }; let s = ''; for (const i of [0, 1]) { try { s += ask(o).t`${ask('a' + i)}${ask('b', i === 0)}`; } catch { s += '!'; } } return s;", "!a1,b")]
    // 字符串 += 右侧挂起期间，先前取走的别名与闭包看到的文本不变，左侧取挂起前的值。
    [InlineData("let s = 'a'; const seen = []; const read = () => s; for (const i of [0, 1, 2]) { s += 'x'; seen.push(s); s += ask('b' + i); seen.push(read()); } return seen.join();", "ax,axb0,axb0x,axb0xb1,axb0xb1x,axb0xb1xb2")]
    [InlineData("let s = 'a'; s += 'b'; const o = { p: s }; const add = v => { s += v; return ask(v); }; s += add('c'); o.p += ask('d'); return s + '|' + o.p;", "abc|abd")]
    // 循环头失败后，被循环变量遮蔽的外层变量仍可读取。
    [InlineData("const v = 'outer'; try { for (const v of ask('head', true)) { } } catch { } return v;", "outer")]
    public void SuspendedEvaluationMatchesSynchronousEvaluation(string body, string expected)
    {
        const string prologue = """
            'use strict';
            const counter = () => ({
                [Symbol.iterator]() {
                    let i = 0;
                    return { next() { log('next'); return { value: i++, done: false }; }, return() { log('return'); return {}; } };
                }
            });
            """;
        var source = "String((function () { " + prologue + body + " })());";

        var synchronousTrace = new List<string>();
        using var synchronousEngine = new Engine();
        synchronousEngine.SetValue("log", new Action<JsValue>(value => synchronousTrace.Add(value.ToString())));
        synchronousEngine.SetValue("ask", new ClrFunction(synchronousEngine, "ask", (_, args) =>
        {
            synchronousTrace.Add("ask " + args[0]);
            return args.Length > 1 && args[1].AsBoolean()
                ? throw new JavaScriptException(synchronousEngine.Intrinsics.Error, "failed")
                : args[0];
        }));
        Assert.Equal(expected, synchronousEngine.Evaluate(source).AsString());

        var trace = new List<string>();
        var answers = new List<JsValue>();
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        engine.SetValue("log", new Action<JsValue>(value => trace.Add(value.ToString())));
        engine.SetValue("ask", engine.Advanced.CreateHostContinuationFunction<(int Index, bool Fails), int>(
            "ask",
            (_, args) =>
            {
                trace.Add("ask " + args[0]);
                answers.Add(args[0]);
                return (answers.Count - 1, args.Length > 1 && args[1].AsBoolean());
            },
            static (request, _) => request.Fails
                ? new ValueTask<int>(Task.FromException<int>(new InvalidOperationException("failed")))
                : ValueTask.FromResult(request.Index),
            (_, index) => answers[index]));
        var task = engine.EvaluateWithHostContinuationsAsync(source, scheduler, static (_, value) => value.AsString());
        scheduler.RunUntil(() => task.IsCompleted);

        Assert.Equal(expected, task.GetAwaiter().GetResult());
        Assert.Equal(synchronousTrace, trace);
    }

    /// <summary>
    /// 超过 256 层的表达式会在求值途中探测剩余栈，挂起与恢复都要经过这些探针。
    /// </summary>
    [Fact]
    public void DeeplyNestedExpressionResumesWithoutReplay()
    {
        var source = "let n = 0; const one = () => { n++; return 1; }; return "
            + string.Concat(Enumerable.Repeat("(one() - ", 400)) + "ask(7)" + new string(')', 400) + " + ':' + n;";
        SuspendedEvaluationMatchesSynchronousEvaluation(source, "7:400");
    }

    [Theory]
    [InlineData("var")]
    [InlineData("let")]
    [InlineData("const")]
    public void CaughtInitializerFailureClearsDeclarationProgress(string kind)
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        engine.SetValue("host", engine.Advanced.CreateHostContinuationFunction<int, string>(
            "host", static (_, args) => (int) args[0].AsNumber(),
            static (request, _) => request == 0
                ? new ValueTask<string>(Task.FromException<string>(new InvalidOperationException("first failure")))
                : ValueTask.FromResult("ok"),
            static (_, value) => JsString.Create(value)));
        var task = engine.EvaluateWithHostContinuationsAsync(
            $$"""
            var events = [];
            function marker(n) { events.push(n); return n; }
            for (var i = 0; i < 2; i++) {
                try { {{kind}} a = marker(i), b = host(i), c = marker(i + 2); }
                catch (e) {}
            }
            events.join(',');
            """, scheduler, static (_, value) => value.AsString());
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.Equal("0,1,3", task.GetAwaiter().GetResult());
    }

    [Theory]
    [InlineData("function f(x = host('blocked')) {} f();", false)]
    [InlineData("function f(x = host('blocked')) {} f();", true)]
    [InlineData("function helper() { return host('blocked'); } function f(x = helper()) {} f();", false)]
    [InlineData("function helper() { return host('blocked'); } function f(x = helper()) {} f();", true)]
    [InlineData("function f({x = host('blocked')} = {}) {} f();", false)]
    [InlineData("function f([x = host('blocked')] = []) {} f();", true)]
    [InlineData("function f({[host('blocked')]: x}) {} f({});", false)]
    [InlineData("({[host('blocked')]: x} = src);", false)]
    [InlineData("({[host('blocked')]: x} = src);", true)]
    [InlineData("var {[host('blocked')]: value} = src;", false)]
    [InlineData("for (var {[host('blocked')]: value} of [src]) {}", true)]
    [InlineData("({missing: x = host('blocked')} = {});", false)]
    [InlineData("[x = host('blocked')] = [];", true)]
    [InlineData("function helper() { return host('blocked'); } ({[helper()]: x} = src);", false)]
    [InlineData("function helper() { return host('blocked'); } [x = helper()] = [];", true)]
    [InlineData("({nested: {[host('blocked')]: x}} = {nested: src});", false)]
    [InlineData("var target = {}; ({ok: target[host('blocked')]} = src);", true)]
    public void UnsupportedInitializationRejectsBeforeEffectsAndDoesNotPoisonTheRun(string source, bool pendingResult)
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshots = 0;
        var operations = 0;
        var conversions = 0;
        engine.SetValue("host", engine.Advanced.CreateHostContinuationFunction<string, string>(
            "host", (_, args) => { snapshots++; return args[0].AsString(); },
            (request, _) =>
            {
                operations++;
                Assert.Equal("allowed", request);
                return pendingResult ? new ValueTask<string>(pending.Task) : ValueTask.FromResult("ok");
            },
            (_, value) => { conversions++; return JsString.Create(value); }));
        engine.SetValue("check", new Action(() =>
        {
            Assert.Equal(0, snapshots);
            Assert.Equal(0, operations);
            Assert.Equal(0, conversions);
            Assert.Equal(0, scheduler.PostCount);
        }));
        var task = engine.EvaluateWithHostContinuationsAsync(
            $$"""
            var hits = 0, x, caught = false;
            var src = { get undefined() { hits++; return 0; }, ok: 1 };
            try { {{source}} } catch (e) { caught = e instanceof Error; }
            check();
            (caught && hits === 0) ? host('allowed') : 'not safely rejected';
            """, scheduler, static (_, value) => value.AsString());
        Assert.False(task.IsCompleted);
        Assert.Equal(1, snapshots);
        Assert.Equal(1, operations);
        Assert.Equal(0, conversions);
        if (pendingResult)
        {
            Assert.Equal(0, scheduler.PostCount);
        }
        pending.SetResult("ok");
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.Equal("ok", task.GetAwaiter().GetResult());
        Assert.Equal(1, conversions);
    }

    [Theory]
    [InlineData("function f(x = api.LoadAsync()) {} f();")]
    [InlineData("function helper() { return api.LoadAsync(); } function f(x = helper()) {} f();")]
    [InlineData("({[api.LoadAsync()]: x} = {});")]
    [InlineData("function helper() { return api.LoadAsync(); } [x = helper()] = [];")]
    public void UnsupportedInitializationRejectsBeforeAsyncClrMethodBody(string source)
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        var service = new Service();
        engine.SetValue("api", service);
        var task = engine.EvaluateWithHostContinuationsAsync(
            $"var x, caught = false; try {{ {source} }} catch (e) {{ caught = e instanceof Error; }} caught;",
            scheduler, static (_, value) => value.AsBoolean());
        Assert.True(task.IsCompleted);
        Assert.True(task.GetAwaiter().GetResult());
        Assert.Equal(0, service.Calls);
        Assert.Equal(0, scheduler.PostCount);

        var allowed = engine.EvaluateWithHostContinuationsAsync("api.LoadAsync();", scheduler, static (_, value) => value.AsString());
        scheduler.RunUntil(() => allowed.IsCompleted);
        Assert.Equal("ok", allowed.GetAwaiter().GetResult());
        Assert.Equal(1, service.Calls);
    }

    [Theory]
    [InlineData("function helper() { return 42; } function f(x = helper()) { return x + ':' + host(); } f();", "42:ok")]
    [InlineData("function f(callback = () => host()) { return callback(); } f();", "ok")]
    [InlineData("var x; ({length: x} = host()); String(x);", "2")]
    [InlineData("var x; [x] = host(); x;", "o")]
    [InlineData("const {length: x} = host(); String(x);", "2")]
    [InlineData("function helper() { return 42; } var {x = helper()} = {}; x + ':' + host();", "42:ok")]
    [InlineData("for (const {x} of [{x: 42}]) { host(); } 'ok';", "ok")]
    public void SupportedInitializationRestoresEffectPermission(string source, string expected)
    {
        using var engine = new Engine();
        using var scheduler = new OwnerScheduler();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations = 0;
        engine.SetValue("host", engine.Advanced.CreateHostContinuationFunction<int, string>(
            "host", static (_, _) => 0,
            (_, _) => { operations++; return new ValueTask<string>(pending.Task); },
            static (_, value) => JsString.Create(value)));
        var task = engine.EvaluateWithHostContinuationsAsync(source, scheduler, static (_, value) => value.AsString());
        Assert.False(task.IsCompleted);
        Assert.Equal(1, operations);
        pending.SetResult("ok");
        scheduler.RunUntil(() => task.IsCompleted);
        Assert.Equal(expected, task.GetAwaiter().GetResult());
        Assert.Equal(1, operations);
    }

    public sealed class Service
    {
        public int Calls { get; private set; }
        public Task<string> LoadAsync() { Calls++; return Task.FromResult("ok"); }
    }

    private sealed class OwnerScheduler : IHostContinuationScheduler, IDisposable
    {
        private readonly int _owner = Environment.CurrentManagedThreadId;
        private readonly ConcurrentQueue<Action> _queue = new();
        private readonly AutoResetEvent _posted = new(false);
        private int _postCount;
        public int PostCount => Volatile.Read(ref _postCount);
        public bool CheckAccess() => Environment.CurrentManagedThreadId == _owner;
        public void Post(Action callback)
        {
            Interlocked.Increment(ref _postCount);
            _queue.Enqueue(callback);
            _posted.Set();
        }
        public void RunUntil(Func<bool> completed)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!completed())
            {
                if (DateTime.UtcNow >= deadline)
                {
                    throw new TimeoutException("Owner 调度器等待超时。");
                }
                if (_queue.TryDequeue(out var callback))
                {
                    callback();
                }
                else
                {
                    _posted.WaitOne(20);
                }
            }
        }
        public void Dispose() => _posted.Dispose();
    }
}
