using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime.Descriptors;

namespace Jint.Tests.PublicInterface;

public class HostScopeOverlayTests
{
    [Fact]
    public void DefaultParentAndGlobalThisAreExplicitAndStable()
    {
        var engine = new Engine();
        var scope = engine.Advanced.CreateScope();
        scope.Parent.Should().BeSameAs(engine.Global);
        scope.GlobalObject.Prototype.Should().BeSameAs(engine.Global);
        scope.GlobalObject.Get("Array").Should().BeSameAs(engine.Global.Get("Array"));
        var descriptor = scope.GlobalObject.GetOwnProperty("globalThis");
        descriptor.Value.Should().BeSameAs(scope.GlobalObject);
        descriptor.Writable.Should().BeTrue();
        descriptor.Configurable.Should().BeTrue();
        descriptor.Enumerable.Should().BeFalse();

        scope.GlobalObject.Set("globalThis", 42).Should().BeTrue();
        scope.GlobalObject.Get("globalThis").AsNumber().Should().Be(42);
        scope.GlobalObject.Delete("globalThis").Should().BeTrue();
        scope.GlobalObject.Get("globalThis").Should().BeSameAs(engine.Global);
        var state = new object();
        scope.HostState = state;
        scope.HostState.Should().BeSameAs(state);
        scope.GlobalObject.HasOwnProperty("HostState").Should().BeFalse();
    }

    [Fact]
    public void ExplicitCatalogDoesNotImplicitlyExposeRealmGlobals()
    {
        var engine = new Engine();
        var catalog = engine.Evaluate("Object.create(null)").AsObject();
        catalog.Set("value", 12);
        var scope = engine.Advanced.CreateScope(catalog);
        scope.GlobalObject.Get("value").AsNumber().Should().Be(12);
        scope.GlobalObject.HasProperty("Array").Should().BeFalse();
        scope.GlobalObject.HasProperty("toString").Should().BeFalse();
    }

    [Fact]
    public void EveryPropertyAssignmentFormShadowsFrozenParent()
    {
        var engine = new Engine();
        var parent = engine.Evaluate("Object.freeze({ direct: 1, increment: 2, compound: 3, logical: 0, destructured: 5, computed: 6 })").AsObject();
        var child = engine.Advanced.CreateScope(parent).GlobalObject;
        engine.SetValue("child", child);
        engine.SetValue("parent", parent);
        engine.Evaluate("""
            'use strict';
            child.direct = 11;
            child.increment++;
            child.compound += 10;
            child.logical ||= 14;
            ({ value: child.destructured } = { value: 15 });
            child['computed'] = 16;
            JSON.stringify([Object.values(child), Object.values(parent)]);
            """).AsString().Should().Be("[[11,3,13,14,15,16],[1,2,3,0,5,6]]");
    }

    [Fact]
    public void InheritedAccessorReadsWithChildReceiverAndWritesDoNotCallSetter()
    {
        var engine = new Engine();
        var parent = engine.Evaluate("""
            var setterCalls = 0;
            ({ get value() { return this.local + 1; }, set value(v) { setterCalls++; } });
            """).AsObject();
        var child = engine.Advanced.CreateScope(parent).GlobalObject;
        child.Set("local", 20);
        engine.SetValue("child", child);
        engine.Evaluate("child.value").AsNumber().Should().Be(21);
        engine.Evaluate("'use strict'; child.value += 1; child.value").AsNumber().Should().Be(22);
        engine.GetValue("setterCalls").AsNumber().Should().Be(0);
        child.GetOwnProperty("value").IsDataDescriptor().Should().BeTrue();
        parent.GetOwnProperty("value").IsAccessorDescriptor().Should().BeTrue();
    }

    [Fact]
    public void OwnRestrictionsAndOwnSetterRemainOrdinary()
    {
        var engine = new Engine();
        var child = engine.Advanced.CreateScope().GlobalObject;
        engine.SetValue("child", child);
        engine.Evaluate("""
            Object.defineProperty(child, 'locked', { value: 3, writable: false, configurable: false });
            Object.defineProperty(child, 'owned', {
                set(v) { this.saved = v; }, get() { return this.saved; }, configurable: true
            });
            child.owned = 19;
            child.owned;
            """).AsNumber().Should().Be(19);
        engine.Evaluate("Reflect.set(child, 'locked', 4)").AsBoolean().Should().BeFalse();
        engine.Evaluate("Reflect.deleteProperty(child, 'locked')").AsBoolean().Should().BeFalse();
        engine.Evaluate("Reflect.defineProperty(child, 'locked', { value: 4 })").AsBoolean().Should().BeFalse();
        engine.Evaluate("(() => { 'use strict'; try { child.locked = 4; } catch(e) { return e instanceof TypeError; } })()").AsBoolean().Should().BeTrue();
        engine.Evaluate("Object.preventExtensions(child); Reflect.set(child, 'Array', 1)").AsBoolean().Should().BeFalse();
        child.Get("locked").AsNumber().Should().Be(3);
    }

    [Fact]
    public void SymbolsDefineDeleteAndEnumerationFollowActualOverlayChain()
    {
        var engine = new Engine();
        var parent = engine.Evaluate("var symbol = Symbol('key'); ({ inherited: 1, duplicate: 2, [symbol]: 3 })").AsObject();
        var child = engine.Advanced.CreateScope(parent).GlobalObject;
        engine.SetValue("child", child);
        engine.SetValue("parent", parent);
        engine.Evaluate("""
            child[symbol] = 9;
            child.duplicate = 4;
            Object.defineProperty(child, 'defined', { value: 5, enumerable: true, configurable: true });
            var enumerated = []; for (var key in child) enumerated.push(key);
            JSON.stringify([Object.keys(child), enumerated, {...child}[symbol],
                Object.getOwnPropertySymbols(child).length, 'inherited' in child,
                child.hasOwnProperty('inherited'), delete child.inherited,
                child.inherited, delete child[symbol], child[symbol], parent[symbol]]);
            """).AsString().Should().Be("[[\"duplicate\",\"defined\"],[\"duplicate\",\"defined\",\"inherited\"],9,1,true,false,true,1,true,3,3]");
    }

    [Fact]
    public void InheritedHolderReflectSetStillUsesOverlayReceiver()
    {
        var engine = new Engine();
        var parent = engine.Evaluate("var calls = 0; Object.freeze({ readOnly: 1, set accessor(v) { calls++; } })").AsObject();
        var child = engine.Advanced.CreateScope(parent).GlobalObject;
        engine.SetValue("child", child);
        engine.SetValue("parent", parent);
        engine.Evaluate("Reflect.set(parent, 'readOnly', 2, child) && Reflect.set(parent, 'accessor', 3, child)").AsBoolean().Should().BeTrue();
        child.Get("readOnly").AsNumber().Should().Be(2);
        child.Get("accessor").AsNumber().Should().Be(3);
        parent.Get("readOnly").AsNumber().Should().Be(1);
        engine.GetValue("calls").AsNumber().Should().Be(0);
    }

    [Fact]
    public void ScopeHolderReflectSetUsesChildOverlayForReadonlyAndAccessorProperties()
    {
        var engine = new Engine();
        var parent = engine.Advanced.CreateScope();
        var child = engine.Advanced.CreateScope(parent.GlobalObject);
        engine.SetValue("parent", parent.GlobalObject);
        engine.SetValue("child", child.GlobalObject);
        engine.Evaluate("""
            var setterCalls = 0;
            Object.defineProperty(parent, 'readOnly', { value: 1, writable: false, configurable: false });
            Object.defineProperty(parent, 'accessor', {
                get() { return this.local; }, set(v) { setterCalls++; }, configurable: false
            });
            child.local = 8;
            function assign() {
                return Reflect.set(parent, 'readOnly', 2, child) && Reflect.set(parent, 'accessor', 3, child);
            }
            var allSucceeded = true;
            for (var i = 0; i < 100; i++) {
                allSucceeded = allSucceeded && child.accessor === 8 && assign();
                delete child.readOnly; delete child.accessor;
            }
            allSucceeded = allSucceeded && assign();
            JSON.stringify([allSucceeded, child.readOnly, child.accessor, parent.readOnly, setterCalls]);
            """).AsString().Should().Be("[true,2,3,1,0]");

        engine.Evaluate("""
            Object.defineProperty(child, 'readOnly', { writable: false });
            Object.defineProperty(child, 'accessor', { set(v) { this.saved = v; }, configurable: true });
            JSON.stringify([Reflect.set(parent, 'readOnly', 4, child),
                Reflect.set(parent, 'accessor', 5, child), child.saved, setterCalls]);
            """).AsString().Should().Be("[false,true,5,0]");
    }

    [Fact]
    public void ScopeHolderPreservesOrdinaryReceiverDescriptorRules()
    {
        var engine = new Engine();
        var parent = engine.Advanced.CreateScope();
        engine.SetValue("parent", parent.GlobalObject);
        engine.Evaluate("""
            var setterCalls = 0;
            Object.defineProperty(parent, 'readOnly', { value: 1, writable: false });
            Object.defineProperty(parent, 'accessor', { set(v) { setterCalls++; this.saved = v; } });
            var receiver = {};
            JSON.stringify([Reflect.set(parent, 'readOnly', 2, receiver),
                Reflect.set(parent, 'accessor', 3, receiver), receiver.saved, setterCalls]);
            """).AsString().Should().Be("[false,true,3,1]");
    }

    [Fact]
    public void BuiltinIteratorResultHolderWritesOnlyToScopeReceiver()
    {
        var engine = new Engine();
        var child = engine.Advanced.CreateScope();
        engine.SetValue("child", child.GlobalObject);
        engine.Evaluate("""
            var result = [9][Symbol.iterator]().next();
            var fresh = Reflect.set(result, 'value', 2, child) && Reflect.set(result, 'done', true, child);
            // Exercise materialized inline descriptors too.
            Object.getOwnPropertyDescriptor(result, 'value'); Object.getOwnPropertyDescriptor(result, 'done');
            var materialized = Reflect.set(result, 'value', 3, child) && Reflect.set(result, 'done', false, child);
            Object.defineProperty(child, 'value', { writable: false });
            var denied = Reflect.set(result, 'value', 4, child);
            JSON.stringify([fresh, materialized, denied, result.value, result.done, child.value, child.done]);
            """).AsString().Should().Be("[true,true,false,9,false,3,false]");
    }

    [Fact]
    public void ApprovedArrayFunctionAndArgumentsHoldersRespectScopeReceiver()
    {
        var engine = new Engine();
        engine.SetValue("child", engine.Advanced.CreateScope().GlobalObject);
        engine.Evaluate("""
            var array = Object.freeze([9]);
            function fn(a, b) {}
            var args = (function(a) { return arguments; })(7);
            var succeeded = Reflect.set(array, '0', 2, child) && Reflect.set(array, 'length', 3, child)
                && Reflect.set(fn, 'length', 4, child) && Reflect.set(args, '0', 5, child);
            JSON.stringify([succeeded, array[0], array.length, fn.length, args[0], child[0], child.length]);
            """).AsString().Should().Be("[true,9,1,2,7,5,4]");
    }

    [Fact]
    public void OrdinaryReceiverKeepsInheritedReadonlyAndSetterRules()
    {
        var engine = new Engine();
        engine.Evaluate("""
            var calls = 0;
            var parent = Object.freeze({ readOnly: 1, set accessor(v) { calls++; this.saved = v; } });
            var child = Object.create(parent);
            JSON.stringify([Reflect.set(child, 'readOnly', 2), Reflect.set(child, 'accessor', 3), child.saved, calls]);
            """).AsString().Should().Be("[false,true,3,1]");
    }

    [Fact]
    public void FixedParentRejectsReplacementButAllowsNoOp()
    {
        var engine = new Engine();
        var parent = engine.Advanced.CreateScope();
        var child = engine.Advanced.CreateScope(parent.GlobalObject);
        engine.SetValue("child", child.GlobalObject);
        engine.SetValue("parent", parent.GlobalObject);
        engine.Evaluate("Reflect.setPrototypeOf(child, parent)").AsBoolean().Should().BeTrue();
        engine.Evaluate("Reflect.setPrototypeOf(child, {})").AsBoolean().Should().BeFalse();
        engine.Evaluate("Reflect.setPrototypeOf(child, null)").AsBoolean().Should().BeFalse();
        engine.Evaluate("(() => { try { Object.setPrototypeOf(child, {}); } catch(e) { return e instanceof TypeError; } })()").AsBoolean().Should().BeTrue();
        child.Parent.Should().BeSameAs(parent.GlobalObject);
        child.GlobalObject.Prototype.Should().BeSameAs(parent.GlobalObject);
    }

    [Fact]
    public void ParentOwnershipAndCyclicPrototypeChainsAreRejected()
    {
        var engine = new Engine();
        var other = new Engine();
        Action foreign = () => engine.Advanced.CreateScope(other.Global);
        foreign.Should().Throw<ArgumentException>();
        var catalog = new CycleObject(engine);
        Action cyclic = () => engine.Advanced.CreateScope(catalog);
        cyclic.Should().Throw<ArgumentException>();
        var mixed = engine.Evaluate("({})").AsObject();
        mixed.Prototype = other.Global;
        Action foreignAncestor = () => engine.Advanced.CreateScope(mixed);
        foreignAncestor.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void NestedObjectsAndFunctionsRetainSharedIdentity()
    {
        var engine = new Engine();
        var parent = engine.Evaluate("({ config: { count: 1 }, run() { return this.config.count; } })").AsObject();
        var a = engine.Advanced.CreateScope(parent).GlobalObject;
        var b = engine.Advanced.CreateScope(parent).GlobalObject;
        a.Get("run").Should().BeSameAs(parent.Get("run"));
        a.Get("config").Should().BeSameAs(b.Get("config"));
        a.Get("config").AsObject().Set("count", 9);
        b.Get("config").AsObject().Get("count").AsNumber().Should().Be(9);
    }

    [Fact]
    public void WarmWritesAndDeletesNeverReplaceParentDescriptor()
    {
        var engine = new Engine();
        var parent = engine.Evaluate("Object.freeze({ value: 1 })").AsObject();
        var child = engine.Advanced.CreateScope(parent).GlobalObject;
        engine.SetValue("child", child);
        var descriptor = parent.GetOwnProperty("value");
        engine.Evaluate("""
            'use strict';
            function update() { child.value += 1; child.value++; }
            for (var i = 0; i < 100; i++) { update(); delete child.value; }
            update(); child.value;
            """).AsNumber().Should().Be(3);
        parent.GetOwnProperty("value").Should().BeSameAs(descriptor);
        descriptor.Value!.AsNumber().Should().Be(1);
        child.GetOwnProperty("value").Value!.AsNumber().Should().Be(3);
    }

    private sealed class CycleObject(Engine engine) : ObjectInstance(engine)
    {
        protected override ObjectInstance GetPrototypeOf() => this;
    }
}
