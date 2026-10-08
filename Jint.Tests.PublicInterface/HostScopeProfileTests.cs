using Jint.Native;
using Jint.Runtime.Descriptors;

namespace Jint.Tests.PublicInterface;

public sealed class HostScopeProfileTests
{
    [Theory]
    [InlineData("throw new Error('example')", "Error")]
    [InlineData("throw new TypeError('example')", "TypeError")]
    [InlineData("throw new RangeError('example')", "RangeError")]
    [InlineData("missingScopedName", "ReferenceError")]
    public void ScopedCatchCanInspectAndReturnStandardErrorValues(string action, string name)
    {
        var engine = new Engine();
        var scope = engine.Advanced.CreateScope();
        engine.Execute($"function run() {{ try {{ {action}; }} catch (error) {{ return error; }} }}", scope);
        var error = engine.Call(scope, engine.GetValue("run", scope)).AsObject();
        engine.SetValue("caught", error, scope);

        Assert.Equal(name, engine.Evaluate("caught.name", scope).AsString());
        Assert.True(engine.Evaluate("caught instanceof Error", scope).AsBoolean());
        Assert.Null(engine.Advanced.CurrentInvocationScope);
    }

    [Theory]
    [InlineData("async function later() {}")]
    [InlineData("function* later() { yield 1; }")]
    [InlineData("const later = async () => 1;")]
    [InlineData("class Later { #value = 1; }")]
    [InlineData("class Later extends Object {}")]
    [InlineData("class Later { static { effect(); } }")]
    [InlineData("function later() { return String.raw`text`; }")]
    [InlineData("function later() { return import('later'); }")]
    [InlineData("const later = /text/;")]
    [InlineData("const later = 1n;")]
    [InlineData("{ using resource = {[Symbol.dispose]() { effect(); }}; }")]
    public void UnsupportedSyntaxRejectsBeforeDeclarationsOrEffects(string code)
    {
        var engine = CreateEngine();
        var scope = engine.Advanced.CreateScope();
        var effects = 0;
        engine.SetValue("effect", new Action(() => effects++));
        var prepared = Engine.PrepareScript("var shouldNotExist = 1; effect(); " + code);

        Assert.Throws<NotSupportedException>(() => engine.Execute(prepared, scope));

        Assert.Equal(0, effects);
        Assert.False(scope.GlobalObject.HasOwnProperty("shouldNotExist"));
        Assert.Null(engine.Advanced.CurrentInvocationScope);
    }

    [Theory]
    [InlineData("(0, eval)('effect()')")]
    [InlineData("eval('effect()')")]
    [InlineData("const compile = Function; compile('effect()')()")]
    [InlineData("const compile = (function() {}).constructor; new compile('effect()')")]
    [InlineData("Function.call(null, 'effect()')")]
    [InlineData("Function.apply(null, ['effect()'])")]
    [InlineData("Reflect.construct(Function, ['effect()'])")]
    [InlineData("Reflect.construct(Promise, [() => effect()])")]
    [InlineData("Reflect.construct(Proxy, [{}, {}])")]
    [InlineData("const compile = Function.bind(null, 'effect()'); compile()")]
    [InlineData("const make = Promise.bind(null, () => effect()); new make()")]
    [InlineData("const make = Proxy; new make({}, { get() { effect(); } })")]
    [InlineData("const make = Proxy.revocable; make({}, {})")]
    [InlineData("const make = Promise; new make(() => effect())")]
    [InlineData("const resolve = Promise.resolve; resolve.call(Promise, 1)")]
    [InlineData("[1].map(Promise.resolve.bind(Promise))")]
    [InlineData("const make = ShadowRealm; new make()")]
    [InlineData("const make = Map; new make()")]
    [InlineData("const make = Set; new make()")]
    [InlineData("const make = Date; new make()")]
    [InlineData("const make = Intl.NumberFormat; new make()")]
    [InlineData("const make = Symbol; make('x')")]
    [InlineData("[1].values().map(x => { effect(); return x; })")]
    [InlineData("Array.fromAsync({get length() { effect(); return 0; }})")]
    [InlineData("Object.defineProperty(Array.fromAsync, 'name', {value: 'from'}); Array.fromAsync({get length() { effect(); return 0; }})")]
    [InlineData("Object.defineProperty(Iterator.prototype.forEach, 'name', {value: 'next'}); [1].values().forEach(effect)")]
    [InlineData("Array.of.call(Date, 1)")]
    [InlineData("Array.from.call(Date, {get length() { effect(); return 0; }})")]
    [InlineData("const a=[1]; a.constructor = {[Symbol.species]: Date}; a.map(x => {effect(); return x;})")]
    [InlineData("(1).toLocaleString('en', {get style() {effect(); return 'decimal';}})")]
    [InlineData("'a'.localeCompare('b', 'en', {get usage() {effect(); return 'sort';}})")]
    public void AliasedUnsupportedOperationsRejectBeforeTheirNativeEffects(string code)
    {
        var engine = CreateEngine();
        var scope = engine.Advanced.CreateScope();
        var effects = 0;
        engine.SetValue("effect", new Action(() => effects++));

        Assert.Throws<NotSupportedException>(() => engine.Execute(Engine.PrepareScript(code), scope));

        Assert.Equal(0, effects);
        Assert.Null(engine.Advanced.CurrentInvocationScope);
    }

    [Theory]
    [InlineData("legacyProxy.x")]
    [InlineData("legacyProxy.x = 2")]
    [InlineData("'x' in legacyProxy")]
    [InlineData("Object.keys(legacyProxy)")]
    [InlineData("Object.getPrototypeOf(legacyProxy)")]
    [InlineData("Object.defineProperty(legacyProxy, 'x', {value: 2})")]
    public void ExistingProxyUseRejectsBeforeAnyTrap(string code)
    {
        var engine = CreateEngine();
        var effects = 0;
        engine.SetValue("effect", new Action(() => effects++));
        engine.Execute("""
            var legacyProxy = new Proxy({x: 1}, {
                get() { effect(); return 1; },
                set() { effect(); return true; },
                has() { effect(); return true; },
                ownKeys() { effect(); return ['x']; },
                getPrototypeOf() { effect(); return null; },
                defineProperty() { effect(); return true; }
            });
            """);
        var scope = engine.Advanced.CreateScope();

        Assert.Throws<NotSupportedException>(() => engine.Execute(Engine.PrepareScript(code), scope));

        Assert.Equal(0, effects);
    }

    [Fact]
    public void ProxyScopeParentRejectsWithoutPrototypeTrap()
    {
        var engine = CreateEngine();
        var effects = 0;
        engine.SetValue("effect", new Action(() => effects++));
        var parent = engine.Evaluate("new Proxy({}, {getPrototypeOf() { effect(); return null; }})").AsObject();

        Assert.Throws<NotSupportedException>(() => engine.Advanced.CreateScope(parent));

        Assert.Equal(0, effects);
    }

    [Fact]
    public void InitialProfileSupportsOrdinaryEs6AndWellKnownIteration()
    {
        var engine = CreateEngine();
        var scope = engine.Advanced.CreateScope();
        var result = engine.Evaluate(Engine.PrepareScript("""
            class Record {
                constructor(value) { this.value = value; }
                score(extra = 2) { return this.value + extra; }
            }
            function make({value = 3} = {}, ...rest) {
                let saved = value;
                return (offset = 1) => new Record(saved + rest[0]).score(offset);
            }
            const fn = make({}, 4);
            const iterable = {
                [Symbol.iterator]() {
                    let n = 0;
                    return { next() { return {value: ++n, done: n > 2}; } };
                }
            };
            let sum = 0;
            for (const n of iterable) sum += n;
            const [first, ...tail] = [1, 2, 3];
            const record = {...{value: fn()}, sum, first, tail};
            const copy = Object.assign({}, JSON.parse(JSON.stringify(record)));
            `${String(copy.value)}:${Number(copy.sum)}:${Boolean(first)}:${Math.max(...tail)}:${Array.from('ok').join('')}`;
            """), scope);

        Assert.Equal("8:3:true:3:ok", result.AsString());
    }

    [Fact]
    public void RenamingSupportedIteratorMethodDoesNotChangeAdmission()
    {
        var engine = CreateEngine();
        var scope = engine.Advanced.CreateScope();

        var result = engine.Evaluate("const iterator = [7].values(); Object.defineProperty(iterator.next, 'name', {value: 'forEach'}); iterator.next().value;", scope);

        Assert.Equal(7, result.AsNumber());
    }

    [Theory]
    [InlineData(false, "9:9,4:9,4:18,8")]
    [InlineData(true, "3:3,4:3,4:6,8")]
    public void OrdinaryArgumentsCarrierSupportsIndexingIterationAndNativeGenerics(bool strict, string expected)
    {
        var engine = CreateEngine();
        var scope = engine.Advanced.CreateScope();
        var directive = strict ? "'use strict';" : "";
        var code = "function sample(first) {" + directive + """
            first = 9;
            return arguments[0] + ':' + Array.from(arguments).join(',') + ':'
                + [...arguments].join(',') + ':'
                + Array.prototype.map.call(arguments, value => value * 2).join(',');
            } sample(3, 4);
            """;

        var result = engine.Evaluate(code, scope);

        Assert.Equal(expected, result.AsString());
    }

    [Fact]
    public void PreparedValidationDoesNotContaminateLegacyMode()
    {
        var engine = CreateEngine();
        var prepared = Engine.PrepareScript("async function legacy() { return 1; } 42;");
        var scope = engine.Advanced.CreateScope();

        Assert.Equal(42, engine.Evaluate(prepared).AsNumber());
        Assert.Throws<NotSupportedException>(() => engine.Evaluate(prepared, scope));
        Assert.Equal(42, engine.Evaluate(prepared).AsNumber());
        Assert.Equal(7, engine.Evaluate("new Function('return 7')()").AsNumber());
        Assert.True(engine.Evaluate("new Proxy({}, {}) !== null").AsBoolean());
    }

    [Fact]
    public void LexicalFunctionEnteredWithScopeStillObeysOperationProfile()
    {
        var engine = CreateEngine();
        var function = engine.Evaluate("(function() { const make = Promise; return new make(() => {}); })");
        var scope = engine.Advanced.CreateScope();

        Assert.Throws<NotSupportedException>(() => engine.Call(scope, function));
    }

    [Fact]
    public void WarmLexicalNativeFastCallCannotBypassScopedProfile()
    {
        var engine = CreateEngine();
        var function = engine.Evaluate("(function() { return Date.now(); })");
        for (var i = 0; i < 5; i++) engine.Call(function);
        var scope = engine.Advanced.CreateScope();

        Assert.Throws<NotSupportedException>(() => engine.Call(scope, function));
    }

    [Fact]
    public void ForeignCallableHiddenInHolderCannotRunInScopedCaller()
    {
        var engine = CreateEngine();
        var foreign = CreateEngine();
        var effects = 0;
        foreign.SetValue("effect", new Action(() => effects++));
        var function = foreign.Evaluate("(function() { effect(); return 1; })");
        var holder = new JsObject(engine);
        holder.Set("function", function);
        engine.SetValue("holder", holder);
        var scope = engine.Advanced.CreateScope();

        Assert.Throws<NotSupportedException>(() => engine.Evaluate("holder.function()", scope));

        Assert.Equal(0, effects);
    }

    [Fact]
    public void ReflectConstructMissingTargetKeepsJavaScriptTypeError()
    {
        var engine = CreateEngine();
        var scope = engine.Advanced.CreateScope();

        Assert.Throws<Jint.Runtime.JavaScriptException>(() => engine.Evaluate("Reflect.construct()"));
        Assert.Throws<Jint.Runtime.JavaScriptException>(() => engine.Evaluate("Reflect.construct()", scope));
    }

    [Fact]
    public void DeepBoundUnsupportedTargetRejectsWithoutRecursiveAdmission()
    {
        var engine = CreateEngine();
        var bound = engine.Evaluate("let deep = Promise.resolve.bind(Promise); for(let i=0; i<3000; i++) deep = deep.bind(null); deep;");
        var scope = engine.Advanced.CreateScope();

        Assert.Throws<NotSupportedException>(() => engine.Call(scope, bound));
    }

    [Theory]
    [InlineData("holder.value")]
    [InlineData("'x'.foreignValue")]
    [InlineData("Number(holder)")]
    [InlineData("String(holder)")]
    [InlineData("[1].map(holder.function)")]
    [InlineData("Reflect.apply(holder.function, null, [])")]
    [InlineData("holder.function.call(null)")]
    [InlineData("holder.function.apply(null, [])")]
    public void NestedForeignExecutableValuesRejectBeforeTheirBodies(string code)
    {
        var engine = CreateEngine();
        var foreign = CreateEngine();
        var effects = 0;
        foreign.SetValue("effect", new Action(() => effects++));
        var function = foreign.Evaluate("(function() { effect(); return 1; })");
        var holder = new JsObject(engine);
        holder.Set("function", function);
        holder.Set("valueOf", function);
        holder.Set("toString", function);
        holder.DefineOwnProperty("value", new GetSetPropertyDescriptor(function, JsValue.Undefined, false, true));
        engine.SetValue("holder", holder);
        engine.SetValue("foreignFunction", function);
        engine.Execute("Object.defineProperty(String.prototype, 'foreignValue', {get: foreignFunction});");
        var scope = engine.Advanced.CreateScope();

        Assert.Throws<NotSupportedException>(() => engine.Evaluate(code, scope));

        Assert.Equal(0, effects);
    }

    [Theory]
    [InlineData("1n", "legacyValue + legacyValue")]
    [InlineData("new Date()", "legacyValue.toString()")]
    [InlineData("new Map()", "legacyValue.size")]
    [InlineData("Promise.resolve(1)", "legacyValue.then(() => {})")]
    [InlineData("AsyncIterator.from({next() {return {done:true};}})", "legacyValue.next()")]
    public void DeferredLegacyValuesRejectAtScopedConsumption(string valueSource, string code)
    {
        var engine = CreateEngine();
        engine.SetValue("legacyValue", engine.Evaluate(valueSource));
        var scope = engine.Advanced.CreateScope();

        Assert.Throws<NotSupportedException>(() => engine.Evaluate(code, scope));
    }

    [Theory]
    [InlineData("({toString() {effect(); return 'x';}})", "nested.join(',')")]
    [InlineData("({toString() {effect(); return 'x';}})", "nested.sort()")]
    [InlineData("({toString() {effect(); return 'x';}})", "String.raw({raw:nested})")]
    [InlineData("({toJSON() {effect(); return 'x';}})", "JSON.stringify(nested)")]
    [InlineData("({toJSON() {effect(); return 'x';}})", "JSON.stringify(holder)")]
    [InlineData("Object.defineProperty([1], '0', {get() {effect(); return 1;}})", "nested.flat()")]
    [InlineData("Object.defineProperty(['x', 1], '0', {get() {effect(); return 'x';}})", "Object.fromEntries(nested)")]
    public void NativeConsumersRejectForeignNestedLeavesBeforeCoercionOrGetter(string valueSource, string code)
    {
        var engine = CreateEngine();
        var foreign = CreateEngine();
        var effects = 0;
        foreign.SetValue("effect", new Action(() => effects++));
        var value = foreign.Evaluate(valueSource);
        var nested = engine.Evaluate("[null, 'b']").AsArray();
        nested.Set("0", value);
        var holder = new JsObject(engine);
        holder.Set("value", value);
        engine.SetValue("nested", nested);
        engine.SetValue("holder", holder);
        var scope = engine.Advanced.CreateScope();

        Assert.Throws<NotSupportedException>(() => engine.Evaluate(code, scope));

        Assert.Equal(0, effects);
    }

    [Theory]
    [InlineData("class extends class Base {constructor() {effect();}} {}", "new klass()")]
    [InlineData("class {#method() {} constructor() {effect();}}", "new klass()")]
    [InlineData("class {#value = 1; constructor() {effect();}}", "new klass()")]
    [InlineData("class {value = 1; constructor() {effect();}}", "new klass()")]
    [InlineData("class {static value = 1; constructor() {effect();}}", "new klass()")]
    [InlineData("class {#value = 1; method() {effect();}}", "klass.prototype.method()")]
    [InlineData("class {#value = 1; static method() {effect();}}", "klass.method()")]
    public void LegacyClassCallablesRetainEnclosingProfileMetadata(string classSource, string code)
    {
        var engine = CreateEngine();
        var effects = 0;
        engine.SetValue("effect", new Action(() => effects++));
        engine.Execute("var klass = " + classSource + ";");
        var scope = engine.Advanced.CreateScope();

        Assert.Throws<NotSupportedException>(() => engine.Evaluate(code, scope));

        Assert.Equal(0, effects);
    }

    [Theory]
    [InlineData("var pattern = {[Symbol.replace]:foreignFunction};", "'abc'.replace(pattern, 'x')")]
    [InlineData("var iterable = {[Symbol.iterator]:foreignFunction};", "Array.from(iterable)")]
    [InlineData("var checker = {[Symbol.hasInstance]:foreignFunction};", "({}) instanceof checker")]
    [InlineData("var iterator={next:foreignFunction}; var iterable={[Symbol.iterator]() {return iterator;}};", "Array.from(iterable)")]
    [InlineData("var iterator={next() {return {value:1, done:false};}, return:foreignFunction}; var iterable={[Symbol.iterator]() {return iterator;}};", "for (const value of iterable) break;")]
    public void ExistingForeignProtocolCallbacksRejectBeforeExecution(string setup, string code)
    {
        var engine = CreateEngine();
        var foreign = CreateEngine();
        var effects = 0;
        foreign.SetValue("effect", new Action(() => effects++));
        var function = foreign.Evaluate("(function() {effect(); return 1;})");
        engine.SetValue("foreignFunction", function);
        engine.Execute(setup);
        var scope = engine.Advanced.CreateScope();

        Assert.Throws<NotSupportedException>(() => engine.Evaluate(code, scope));

        Assert.Equal(0, effects);
    }

    private static Engine CreateEngine() => new(options => options.TimeoutInterval(TimeSpan.FromSeconds(30)));
}
