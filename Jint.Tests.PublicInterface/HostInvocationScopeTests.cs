#nullable enable
using System.Runtime.CompilerServices;
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Descriptors;

namespace Jint.Tests.PublicInterface;

public class HostInvocationScopeTests
{
    [Fact]
    public void LegacyCallWithNullThisRemainsUnambiguousAndUsesItsRealmGlobal()
    {
        var engine = new Engine();
        var callable = engine.Evaluate("(function(){ return this === globalThis; })");
        engine.Call(callable, null!, Array.Empty<JsValue>()).AsBoolean().Should().BeTrue();
    }

    [Fact]
    public void OneFunctionAndRealClosureUseTheCallingScopesPropertyRoot()
    {
        var engine = new Engine();
        var parent = engine.Advanced.CreateScope();
        engine.Execute("""
            var score = 0;
            const fixedId = 17;
            let calls = 0;
            function make() { const captured = 23; return function(x) {
                score += x; ++calls; return [fixedId, captured, score, calls].join(':');
            }; }
            var run = make();
            """, parent);
        var function = engine.GetValue("run", parent);
        var a = engine.Advanced.CreateScope(parent.GlobalObject);
        var b = engine.Advanced.CreateScope(parent.GlobalObject);

        engine.Call(a, function, new JsValue[] { 2 }).AsString().Should().Be("17:23:2:1");
        engine.Call(b, function, new JsValue[] { 4 }).AsString().Should().Be("17:23:4:2");
        engine.Call(a, function, new JsValue[] { 3 }).AsString().Should().Be("17:23:5:3");
        engine.GetValue("run", parent).Should().BeSameAs(function);
        engine.GetValue("score", parent).AsNumber().Should().Be(0);
        engine.GetValue("score", b).AsNumber().Should().Be(4);
        engine.Global.HasOwnProperty("run").Should().BeFalse();
    }

    [Fact]
    public void DynamicLexicalDynamicChainTransportsScopeWithoutChangingCreationMode()
    {
        var engine = new Engine();
        engine.Execute("var score = 100; function bridge(h) { function lexical() { return score; } return [lexical(), h()]; }");
        var parent = engine.Advanced.CreateScope();
        engine.Execute("var score=1; function h(){ return score; } function run(){ return bridge(h).join(':'); }", parent);
        var run = engine.GetValue("run", parent);
        var a = engine.Advanced.CreateScope(parent.GlobalObject);
        var b = engine.Advanced.CreateScope(parent.GlobalObject);
        engine.SetValue("score", JsNumber.Create(7), a);
        engine.SetValue("score", JsNumber.Create(9), b);

        for (var i = 0; i < 5; i++)
        {
            engine.Call(a, run).AsString().Should().Be("100:7");
            engine.Call(b, run).AsString().Should().Be("100:9");
        }
        engine.GetValue("score").AsNumber().Should().Be(100);
    }

    [Fact]
    public void ArrowThisRemainsCreationBindingWhileGlobalThisUsesInvocationScope()
    {
        var engine = new Engine();
        var a = engine.Advanced.CreateScope();
        engine.Execute("var arrow = () => [this, globalThis]; function ordinary() { return this; }", a);
        var b = engine.Advanced.CreateScope(a.GlobalObject);
        var result = engine.Call(b, engine.GetValue("arrow", a)).AsArray();
        result.Get("0").Should().BeSameAs(a.GlobalObject);
        result.Get("1").Should().BeSameAs(b.GlobalObject);
        engine.Call(b, engine.GetValue("ordinary", a)).Should().BeSameAs(b.GlobalObject);
        engine.Call(engine.GetValue("ordinary", a), b, a.GlobalObject, Array.Empty<JsValue>()).Should().BeSameAs(a.GlobalObject);
    }

    [Fact]
    public void NestedHostEntriesRestoreEnvelopeOnReturnAndException()
    {
        var engine = new Engine();
        var a = engine.Advanced.CreateScope();
        var b = engine.Advanced.CreateScope(a.GlobalObject);
        engine.SetValue("marker", JsString.Create("a"), a);
        engine.SetValue("marker", JsString.Create("b"), b);
        engine.SetValue("nested", (Func<string>) (() =>
        {
            engine.Advanced.CurrentInvocationScope.Should().BeSameAs(a);
            engine.Evaluate("marker", b).AsString().Should().Be("b");
            engine.Advanced.CurrentInvocationScope.Should().BeSameAs(a);
            ((Action) (() => engine.Evaluate("throw new Error('inner')", b))).Should().Throw<JavaScriptException>();
            engine.Advanced.CurrentInvocationScope.Should().BeSameAs(a);
            return "ok";
        }));
        engine.Evaluate("nested() + marker", a).AsString().Should().Be("oka");
        engine.Advanced.CurrentInvocationScope.Should().BeNull();
    }

    [Fact]
    public void MissingScopeIsRejectedBeforeDefaultParametersOrConstructorEffects()
    {
        var engine = new Engine();
        var scope = engine.Advanced.CreateScope();
        var effects = 0;
        engine.SetValue("touch", (Action) (() => effects++));
        engine.Execute("function f(x=touch()){ touch(); return 1; } function C(){ touch(); } function leaf(){return 1;} function register(x){return x;}", scope);
        foreach (var name in new[] { "f", "leaf", "register" })
        {
            var callable = engine.GetValue(name, scope);
            var effectsBeforeMissingScope = effects;
            ((Action) (() => engine.Call(callable))).Should().Throw<InvalidOperationException>();
            effects.Should().Be(effectsBeforeMissingScope);
            engine.Call(scope, callable).Should().NotBeNull();
        }
        effects = 0;
        ((Action) (() => engine.Construct(engine.GetValue("C", scope)))).Should().Throw<InvalidOperationException>();
        effects.Should().Be(0);
        engine.Evaluate("1+2").AsNumber().Should().Be(3);
    }

    [Fact]
    public void ImplicitHostConvenienceEntriesAreRejectedInsideScopedCode()
    {
        var engine = new Engine();
        var scope = engine.Advanced.CreateScope();
        engine.SetValue("probe", (Action) (() =>
        {
            ((Action) (() => engine.Evaluate("1"))).Should().Throw<InvalidOperationException>();
            ((Action) (() => engine.GetValue("Object"))).Should().Throw<InvalidOperationException>();
            ((Action) (() => engine.SetValue("leaked", 1))).Should().Throw<InvalidOperationException>();
        }));
        engine.Execute("probe()", scope);
        engine.Global.HasOwnProperty("leaked").Should().BeFalse();
    }

    [Fact]
    public void ScopeOwnerIsEstablishedBeforeAnyContinuationHasStarted()
    {
        var engine = new Engine();
        var scope = engine.Advanced.CreateScope();
        engine.Execute("function run(){return 42;}", scope);
        var callable = engine.GetValue("run", scope);
        Exception? failure = null;
        var otherThread = new Thread(() =>
        {
            try
            {
                ((Action) (() => engine.Advanced.CreateScope())).Should().Throw<InvalidOperationException>();
                ((Action) (() => engine.SetValue("x", JsValue.Null, scope))).Should().Throw<InvalidOperationException>();
                ((Action) (() => engine.Call(scope, callable))).Should().Throw<InvalidOperationException>();
                ((Action) (() => _ = engine.Advanced.CurrentInvocationScope)).Should().Throw<InvalidOperationException>();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        otherThread.Start();
        otherThread.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
        failure.Should().BeNull();
        engine.Call(scope, callable).AsNumber().Should().Be(42);
        engine.Advanced.CurrentInvocationScope.Should().BeNull();
    }

    [Fact]
    public void TopLevelDeclarationsStayOwnAndPreserveLexicalTdzAndConst()
    {
        var engine = new Engine();
        var parent = engine.Advanced.CreateScope();
        engine.Execute("var value=9;", parent);
        var child = engine.Advanced.CreateScope(parent.GlobalObject);
        engine.Execute("var value; function own(){return value;} let local=4; const fixed=8;", child);
        engine.GetValue("value", child).Should().BeSameAs(JsValue.Undefined);
        engine.GetValue("value", parent).AsNumber().Should().Be(9);
        engine.SetValue("value", JsNumber.Create(5), child);
        engine.GetValue("value", child).AsNumber().Should().Be(5);
        child.GlobalObject.GetOwnProperty("value").Configurable.Should().BeFalse();
        child.GlobalObject.HasOwnProperty("own").Should().BeTrue();
        engine.Evaluate("local + fixed", child).AsNumber().Should().Be(12);
        ((Action) (() => engine.Execute("fixed=9", child))).Should().Throw<JavaScriptException>();
        ((Action) (() => engine.Execute("later; let later=2", engine.Advanced.CreateScope()))).Should().Throw<JavaScriptException>();
        ((Action) (() => engine.Execute("'use strict'; absent=1", child))).Should().Throw<JavaScriptException>();
        engine.Execute("sloppy=3", child);
        child.GlobalObject.Get("sloppy").AsNumber().Should().Be(3);
        engine.Global.HasOwnProperty("sloppy").Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompletedSynchronousScopeReleasesWarmLexicalBridgeAndReceiverWitnesses(bool warm)
    {
        var engine = new Engine();
        engine.Execute("""
            function lexical(input) {
                if (arguments[0] !== input) throw 'arguments';
                if (input.amount > 0) { let local = input; local.amount += 1; }
                try { throw input; } catch (caught) { caught.amount++; }
                for (let i=0;i<2;i++) input.amount += i;
                return input.payload.answer;
            }
            """);
        var parent = engine.Advanced.CreateScope();
        engine.Execute("function run(input) { for(let i=0;i<1;i++) {} if(this !== globalThis) throw 'this'; return lexical(input); }", parent);
        var callable = engine.GetValue("run", parent);
        var references = InvokeTemporaryScope(engine, parent, callable, warm);
        for (var i = 0; i < 5; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        references.All(reference => !reference.IsAlive).Should().BeTrue();
        GC.KeepAlive(engine);
        GC.KeepAlive(parent);
        GC.KeepAlive(callable);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] InvokeTemporaryScope(Engine engine, JsScope parent, JsValue callable, bool warm)
    {
        var child = engine.Advanced.CreateScope(parent.GlobalObject);
        var state = new object();
        child.HostState = state;
        var input = engine.Evaluate("({amount:1,payload:{answer:42}})");
        input.AsObject().FastSetProperty("extra",
            new PropertyDescriptor(JsValue.Null, writable: true, enumerable: true, configurable: true));
        var payload = input.AsObject().Get("payload");
        for (var iteration = 0; iteration < (warm ? 3 : 1); iteration++)
        {
            engine.Call(child, callable, new[] { input }).AsNumber().Should().Be(42);
        }
        return new[] { new WeakReference(child), new WeakReference(child.GlobalObject), new WeakReference(state), new WeakReference(input), new WeakReference(payload) };
    }
}
