using System;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;
using Jint.Runtime.Descriptors;

namespace Jint.Tests.PublicInterface;

public class HostObjectSealTests
{
    private static Engine CreateEngine()
    {
        var engine = new Engine();
        engine.SetValue("seal", new Func<ObjectInstance, ObjectInstance>(engine.Advanced.SealObject));
        return engine;
    }

    [Theory]
    [InlineData("o.x = 1")]
    [InlineData("o.y = 2")]
    [InlineData("o[s] = 3")]
    [InlineData("delete o.x")]
    [InlineData("Reflect.deleteProperty(o, 'x')")]
    [InlineData("Reflect.set(o, 'x', 1)")]
    [InlineData("Reflect.defineProperty(o, 'x', { value: 2 })")]
    [InlineData("Reflect.setPrototypeOf(o, {})")]
    [InlineData("Object.freeze(o)")]
    public void DirectMutationThrowsInBothModes(string expression)
    {
        foreach (var strict in new[] { "", "'use strict';" })
        {
            var engine = CreateEngine();
            engine.Execute("var s = Symbol(); var o = { x: 1, [s]: 1 }; seal(o)");
            Assert.Throws<JavaScriptException>(() => engine.Execute(strict + expression));
            engine.Evaluate("o.x === 1 && o[s] === 1 && !Object.hasOwn(o, 'y')").AsBoolean().Should().BeTrue();
        }
    }

    [Fact]
    public void SealPreservesIdentityAttributesNoOpsAndDescriptorCopies()
    {
        var engine = CreateEngine();
        var target = engine.Evaluate("({ x: 1 })").AsObject();
        engine.SetValue("o", target);
        engine.Advanced.SealObject(target).Should().BeSameAs(target);
        engine.Advanced.SealObject(target).Should().BeSameAs(target);
        engine.Advanced.IsObjectSealed(target).Should().BeTrue();
        engine.Evaluate("!Object.isExtensible(o) && Object.isSealed(o) && !Object.isFrozen(o)").AsBoolean().Should().BeTrue();
        engine.Evaluate("Reflect.defineProperty(o, 'x', { value: 1, writable: true }) && Reflect.defineProperty(o, 'x', {}) && delete o.absent && Reflect.setPrototypeOf(o, Object.getPrototypeOf(o)) && Object.seal(o) === o").AsBoolean().Should().BeTrue();
        engine.Execute("var d = Object.getOwnPropertyDescriptor(o, 'x'); d.value = 100; d.writable = false");
        engine.Evaluate("o.x === 1 && Object.getOwnPropertyDescriptor(o, 'x').writable").AsBoolean().Should().BeTrue();
    }

    [Fact]
    public void HolderAndReceiverHaveIndependentProtection()
    {
        var engine = CreateEngine();
        engine.Execute("var parent = { x: 1 }; seal(parent); var child = Object.create(parent); child.x = 2; var other = {}; Reflect.set(parent, 'x', 3, other)");
        engine.Evaluate("parent.x === 1 && child.x === 2 && Object.hasOwn(child, 'x') && other.x === 3").AsBoolean().Should().BeTrue();
        engine.Execute("seal(child)");
        Assert.Throws<JavaScriptException>(() => engine.Execute("Reflect.set(parent, 'x', 4, child)"));
        engine.Execute("var calls = 0; var holder = { set x(v) { calls++; this.saved = v; } }; seal(holder); var receiver = {}; Reflect.set(holder, 'x', 5, receiver)");
        engine.Evaluate("calls === 1 && receiver.saved === 5").AsBoolean().Should().BeTrue();
        engine.Execute("seal(receiver)");
        Assert.Throws<JavaScriptException>(() => engine.Execute("Reflect.set(holder, 'x', 6, receiver)"));
        engine.Evaluate("calls").AsNumber().Should().Be(1);
        Assert.Throws<JavaScriptException>(() => engine.Execute("holder.x = 7"));
        engine.Evaluate("calls").AsNumber().Should().Be(1);
    }

    [Fact]
    public void SourceGetterSealingTargetStopsAssignCommit()
    {
        var engine = CreateEngine();
        engine.Execute("var target = { x: 1 }; var source = { get x() { seal(target); return 2; } }");
        Assert.Throws<JavaScriptException>(() => engine.Execute("Object.assign(target, source)"));
        engine.Evaluate("target.x").AsNumber().Should().Be(1);
    }

    [Fact]
    public void WarmMemberWriteCachesRespectSealAndReentrantRhs()
    {
        var engine = CreateEngine();
        engine.Execute("var o = { x: 0 }; function write(v) { o.x = v; } for (var i = 0; i < 100; i++) write(i); seal(o)");
        Assert.Throws<JavaScriptException>(() => engine.Invoke("write", 9));
        engine.Evaluate("o.x").AsNumber().Should().Be(99);
        engine.Execute("var fresh = { x: 1 }; function rhs() { seal(fresh); return 2; }");
        Assert.Throws<JavaScriptException>(() => engine.Execute("fresh.x = rhs()"));
        engine.Evaluate("fresh.x").AsNumber().Should().Be(1);
    }

    [Theory]
    [InlineData("o.text += 'c'", false)]
    [InlineData("with (o) { text += 'c' }", false)]
    [InlineData("o.text += { toString() { seal(o); return 'c'; } }", true)]
    public void RopeAssignmentCannotChangeProtectedCarrierBeforeWriteGate(string assignment, bool sealDuringConversion)
    {
        var engine = CreateEngine();
        engine.Execute("var o = { text: 'a' }; o.text += 'b'");
        if (!sealDuringConversion)
        {
            engine.Execute("seal(o)");
        }
        Assert.Throws<JavaScriptException>(() => engine.Execute(assignment));
        engine.Evaluate("o.text").AsString().Should().Be("ab");
    }

    [Fact]
    public void ProtectedRopeAliasesAppendIntoIndependentValues()
    {
        var engine = CreateEngine();
        // Object literals intentionally keep the existing carrier. Seal must protect it even
        // when the variable holding that carrier predates the property and its protection.
        engine.Execute("let text = 'a'; text += 'b'; var o = { text }; seal(o); text += 'c'; var child = Object.create(o); child.text += 'd'; let alias = o.text; alias += 'e'; var concatenated = o.text.concat('f')");
        engine.Evaluate("o.text === 'ab' && text === 'abc' && child.text === 'abd' && alias === 'abe' && concatenated === 'abf'").AsBoolean().Should().BeTrue();
    }

    [Fact]
    public void ProtectedCustomGlobalRopeAssignmentCannotSkipGlobalWriteGate()
    {
        var engine = new Engine(o => o.UseHostFactory(_ => new OrdinaryGlobalHost()));
        engine.Execute("var text = 'a'; text += 'b'");
        engine.Advanced.SealObject(engine.Evaluate("this").AsObject());
        Assert.Throws<JavaScriptException>(() => engine.Execute("text += 'c'"));
        engine.Evaluate("text").AsString().Should().Be("ab");
    }

    [Fact]
    public void FunctionCallsAndCapturesAndNestedObjectsRemainMutable()
    {
        var engine = CreateEngine();
        engine.Execute("var f = (function() { var captured = 0; return function F() { return ++captured; }; })(); var nested = { x: 0 }; var o = { nested }; seal(f); seal(o)");
        engine.Invoke("f").AsNumber().Should().Be(1);
        engine.Invoke("f").AsNumber().Should().Be(2);
        engine.Execute("o.nested.x = 3; var instance = new f()");
        engine.Evaluate("nested.x").AsNumber().Should().Be(3);
        engine.Evaluate("Object.isSealed(f) && f.name === 'F' && f.length === 0 && typeof f.prototype === 'object' && Object.hasOwn(f, 'arguments') && Object.hasOwn(f, 'caller')").AsBoolean().Should().BeTrue();
        Assert.Throws<JavaScriptException>(() => engine.Execute("f.prototype = {}"));
    }

    [Fact]
    public void HostMutationApisAndForeignEngineAreRejected()
    {
        var engine = CreateEngine();
        var target = engine.Evaluate("({ x: 1 })").AsObject();
        engine.Advanced.SealObject(target);
        Assert.Throws<JavaScriptException>(() => target.Set("x", 2));
        Assert.Throws<JavaScriptException>(() => target.FastSetDataProperty("x", 2));
        Assert.Throws<JavaScriptException>(() => target.FastSetProperty("x", new PropertyDescriptor(2, PropertyFlag.ConfigurableEnumerableWritable)));
        Assert.Throws<JavaScriptException>(() => target.CreateDataProperty("x", 2));
        Assert.Throws<JavaScriptException>(() => target.RemoveOwnProperty("x"));
        target.RemoveOwnProperty("absent");
        Assert.Throws<InvalidOperationException>(() => new Engine().Advanced.SealObject(target));
        Assert.Throws<InvalidOperationException>(() => new Engine().Advanced.IsObjectSealed(target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HostKeyConversionCannotSealThenBypassPropertyMutation(bool remove)
    {
        var engine = CreateEngine();
        var target = engine.Evaluate("var target = { x: 1 }; target").AsObject();
        var key = engine.Evaluate("({ toString() { seal(target); return 'x'; } })");
        if (remove)
        {
            Assert.Throws<JavaScriptException>(() => target.RemoveOwnProperty(key));
        }
        else
        {
            Assert.Throws<JavaScriptException>(() => target.DefineOwnProperty(key, new PropertyDescriptor(2, PropertyFlag.None)));
        }
        target.Get("x").AsNumber().Should().Be(1);
        engine.Advanced.IsObjectSealed(target).Should().BeTrue();
    }

    private sealed class UnsupportedObject : ObjectInstance
    {
        public UnsupportedObject(Engine engine) : base(engine) { }
    }

    [Fact]
    public void UnsupportedOrLazyTargetsFailBeforeIntegrityChange()
    {
        var engine = CreateEngine();
        var custom = new UnsupportedObject(engine);
        Assert.Throws<NotSupportedException>(() => engine.Advanced.SealObject(custom));
        custom.Extensible.Should().BeTrue();
        var target = new JsObject(engine);
        var calls = 0;
        target.FastSetProperty("lazy", PropertyDescriptor.CreateLazy(0, _ => { calls++; return JsNumber.Create(1); }));
        Assert.Throws<NotSupportedException>(() => engine.Advanced.SealObject(target));
        calls.Should().Be(0);
        target.Extensible.Should().BeTrue();
        target.GetOwnProperty("lazy").Configurable.Should().BeTrue();
        target.Get("lazy");
        engine.Advanced.SealObject(target);
        calls.Should().Be(1);
        Assert.Throws<NotSupportedException>(() => engine.Advanced.SealObject(engine.Evaluate("new Map()").AsObject()));
    }

    private sealed class OrdinaryGlobalHost : Host
    {
        protected override ObjectInstance CreateGlobalObject(Realm realm) => new JsObject(Engine);
    }

    [Fact]
    public void SnapshotRejectsSealedGlobalBeforeRestoringAnyBindingsOrClearingJobs()
    {
        var engine = new Engine(o => o.UseHostFactory(_ => new OrdinaryGlobalHost()));
        engine.SetValue("seal", new Func<ObjectInstance, ObjectInstance>(engine.Advanced.SealObject));
        var pending = engine.Advanced.RegisterPromise();
        engine.SetValue("pending", pending.Promise);
        engine.Execute("var x = 1; let lexical = 1;");
        var snapshot = engine.Advanced.CaptureGlobalSnapshot();
        engine.Execute("x = 2; lexical = 2;");
        // The continuation writes a nested object, which stays mutable after sealing the global.
        // Its execution proves the refused restore neither clears nor advances the promise's generation.
        engine.Execute("var result = { done: false }; pending.then(() => { result.done = true; })");
        var global = engine.Evaluate("this").AsObject();
        engine.Advanced.SealObject(global);
        Assert.Throws<JavaScriptException>(() => engine.Advanced.RestoreGlobalSnapshot(snapshot));
        engine.Evaluate("x === 2 && lexical === 2").AsBoolean().Should().BeTrue();
        engine.Advanced.IsObjectSealed(global).Should().BeTrue();
        pending.Resolve(JsValue.Undefined);
        engine.Advanced.ProcessTasks();
        engine.Evaluate("result.done").AsBoolean().Should().BeTrue();
    }
}
