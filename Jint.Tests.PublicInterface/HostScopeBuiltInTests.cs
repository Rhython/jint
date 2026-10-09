using Jint.Native;
using Jint.Runtime.Interop;

namespace Jint.Tests.PublicInterface;

public sealed class HostScopeBuiltInTests
{
    [Theory]
    [InlineData("return /a+/gi.test('AA') + ':' + new RegExp('b', 'g').exec('abc').index;", "true:1")]
    [InlineData("return [...'a1b2'.matchAll(/([a-z])(\\d)/g)].map(m => m[2]).join(',');", "1,2")]
    [InlineData("return 'a1b2'.replace(/\\d/g, n => Number(n) * 2) + ':' + 'a,b;c'.split(/[,;]/).join('-');", "a2b4:a-b-c")]
    [InlineData("return String((2n ** 64n) + BigInt(3)) + ':' + BigInt.asUintN(8, -1n) + ':' + Object(1n).valueOf();", "18446744073709551619:255:1")]
    [InlineData("const s = Symbol('key'); const o = {[s]: 7}; return o[s] + ':' + Symbol.keyFor(Symbol.for('shared')) + ':' + Object(s).valueOf().description;", "7:shared:key")]
    [InlineData("const m = new Map([['a', 1]]); m.set('b', 2); let n = 0; m.forEach(v => n += v); return m.size + ':' + [...m.values()].join(',') + ':' + n;", "2:1,2:3")]
    [InlineData("const s = new Set([1, 2, 2]); s.add(3); s.delete(1); return [...s].join(',') + ':' + s.has(3);", "2,3:true")]
    [InlineData("const key = {}; const m = new WeakMap([[key, 4]]); const s = new WeakSet([key]); return m.get(key) + ':' + s.has(key) + ':' + (new WeakRef(key).deref() === key);", "4:true:true")]
    [InlineData("const d = new Date('2020-01-02T00:00:00Z'); d.setUTCDate(3); return d.toISOString() + ':' + (Date.parse(d.toISOString()) === d.getTime());", "2020-01-03T00:00:00.000Z:true")]
    [InlineData("return new Intl.NumberFormat('en-US', {useGrouping: false}).format(1234) + ':' + new Intl.Collator('en').compare('a', 'b');", "1234:-1")]
    [InlineData("return (123).toLocaleString('en-US') + ':' + 'ABC'.toLocaleLowerCase('en') + ':' + ['a'].toLocaleString('en');", "123:abc:a")]
    [InlineData("const b = new ArrayBuffer(4); const d = new DataView(b); d.setUint16(0, 258); return new Uint8Array(b).join(',') + ':' + d.getUint16(0);", "1,2,0,0:258")]
    [InlineData("return Uint8Array.from([1, 2], x => x + 1).map(x => x * 2).join(',') + ':' + new BigInt64Array([3n])[0];", "4,6:3")]
    [InlineData("const a = new Int32Array(new SharedArrayBuffer(4)); Atomics.store(a, 0, 4); return Atomics.add(a, 0, 2) + ':' + Atomics.load(a, 0);", "4:6")]
    [InlineData("return Iterator.from([1, 2, 3]).map(x => x * 2).filter(x => x > 2).take(2).toArray().join(',');", "4,6")]
    [InlineData("return Iterator.concat([1], [2]).toArray().join(',');", "1,2")]
    [InlineData("return Temporal.PlainDate.from('2020-01-02').add({days: 1}).toString();", "2020-01-03")]
    [InlineData("return new AggregateError([new Error('x')], 'many').errors[0].message;", "x")]
    [InlineData("function tag(parts, n) { return parts.raw[0] + n; } return tag`value:${3}` + ':' + String.raw`raw`;", "value:3:raw")]
    [InlineData("class Base { value() { return 3; } } class Child extends Base { #n = 4; field = 2; static total; static { this.total = 5; } value() { return super.value() + this.#n + this.field; } } return new Child().value() + ':' + Child.total;", "9:5")]
    [InlineData("class Values extends Array { sum() { return this.reduce((a,b) => a+b, 0); } } const v = new Values(1,2); return v.map(x => x+1).sum();", "5")]
    [InlineData("class C { #n = 1; get #v() { return this.#n; } set #v(n) { this.#n = n; } update() { this.#v = 7; return this.#v; } } return new C().update();", "7")]
    [InlineData("class C { accessor value = 2; } const c = new C(); c.value = 7; return c.value;", "7")]
    [InlineData("function double(value) { return function() { return value.call(this) * 2; }; } class C { @double value() { return 3; } } return new C().value();", "6")]
    [InlineData("function double() { return value => value * 2; } class C { @double value = 3; } return new C().value;", "6")]
    [InlineData("function change(value, ctx) { ctx.addInitializer(function() { this.added = 4; }); return {init(v) { return v * 2; }}; } class C { @change accessor value = 3; } const c = new C(); return c.value + ':' + c.added;", "6:4")]
    [InlineData("function change(value, ctx) { ctx.addInitializer(function() { this.added = 4; }); return value; } @change class C {} return C.added;", "4")]
    public void CommonSynchronousFeaturesWorkWithSourcePreparedAndParseOnlyTrees(string body, string expected)
    {
        var source = "(function() { " + body + " })()";
        var prepared = Engine.PrepareScript(source);
        var parseOnly = Engine.PrepareScript(source, options: new ScriptPreparationOptions { StaticAnalysis = false });
        using var engine = new Engine(options => options.TimeoutInterval(TimeSpan.FromSeconds(30)));
        var a = engine.Advanced.CreateScope();
        var b = engine.Advanced.CreateScope();
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(expected, engine.Evaluate(source, a).ToString());
            Assert.Equal(expected, engine.Evaluate(prepared, a).ToString());
            Assert.Equal(expected, engine.Evaluate(prepared, b).ToString());
            Assert.Equal(expected, engine.Evaluate(parseOnly, b).ToString());
        }
        Assert.Null(engine.Advanced.CurrentInvocationScope);
    }

    [Fact]
    public void SharedBuiltInStateSurvivesScopeSwitchesWhileBindingsRemainLocal()
    {
        using var engine = new Engine();
        var parent = engine.Advanced.CreateScope();
        engine.Execute("var shared = new Map(); var pattern = /a/g; var count = 0;", parent);
        engine.Advanced.SealObject(parent.GlobalObject);
        var a = engine.Advanced.CreateScope(parent.GlobalObject);
        var b = engine.Advanced.CreateScope(parent.GlobalObject);

        engine.Execute("shared.set('value', 7); pattern.test('aa'); /(first)/.exec('first'); count = 1;", a);
        Assert.Equal("7:1:first:0", engine.Evaluate("[shared.get('value'), pattern.lastIndex, RegExp.$1, count].join(':')", b).AsString());
        engine.Execute("pattern.test('aa'); count = 2;", b);
        Assert.Equal(2, engine.Evaluate("pattern.lastIndex", a).AsNumber());
        Assert.Equal(1, engine.GetValue("count", a).AsNumber());
        Assert.Equal(0, engine.GetValue("count", parent).AsNumber());
    }

    [Theory]
    [InlineData("new Map([['x', 7]])", "value.get('x')", "7")]
    [InlineData("/a/g", "value.test('aa') + ':' + value.lastIndex", "true:1")]
    [InlineData("new Date(0)", "value.toISOString()", "1970-01-01T00:00:00.000Z")]
    [InlineData("3n", "value + 2n", "5")]
    [InlineData("new Uint8Array([7])", "value[0]", "7")]
    public void ExistingSameEngineValuesCanBeConsumedInScope(string source, string use, string expected)
    {
        using var engine = new Engine();
        var value = engine.Evaluate(source);
        var scope = engine.Advanced.CreateScope();
        engine.SetValue("value", value, scope);
        Assert.Same(value, engine.GetValue("value", scope));
        Assert.Equal(expected, engine.Evaluate(use, scope).ToString());
    }

    [Fact]
    public void ClassMembersAndSynchronousCallbacksObserveTheInvocationScope()
    {
        using var engine = new Engine();
        var parent = engine.Advanced.CreateScope();
        engine.Execute("""
            var id = 'parent';
            class Base { value() { return id; } }
            class Child extends Base { #id = id; value() { return this.#id + ':' + super.value(); } }
            function run() {
                const obj = new Child();
                return obj.value() + ':' + new Map([['x', id]]).get('x') + ':'
                    + 'x'.replace(/x/, () => id) + ':' + Iterator.from([0]).map(() => id).toArray()[0];
            }
            """, parent);
        var function = engine.GetValue("run", parent);
        var a = engine.Advanced.CreateScope(parent.GlobalObject);
        var b = engine.Advanced.CreateScope(parent.GlobalObject);
        engine.SetValue("id", "A", a);
        engine.SetValue("id", "B", b);
        Assert.Equal("A", engine.Evaluate("'x'.replace(/x/, () => id)", a).AsString());
        Assert.Equal("A", engine.Evaluate("Iterator.from([0]).map(() => id).toArray()[0]", a).AsString());
        Assert.Equal("prefix:A:A", engine.Evaluate("'prefix:' + 'x'.replace(/x/, () => id) + ':' + Iterator.from([0]).map(() => id).toArray()[0]", a).AsString());
        Assert.Equal("A:A:A:A:A", engine.Call(a, function).AsString());
        Assert.Equal("B:B:B:B:B", engine.Call(b, function).AsString());
        Assert.Equal("A:A:A:A:A", engine.Call(a, function).AsString());
    }

    [Fact]
    public void TaggedTemplateCannotReturnAForeignHostValue()
    {
        using var engine = new Engine();
        using var foreign = new Engine();
        var scope = engine.Advanced.CreateScope();
        var value = new JsObject(foreign);
        engine.SetValue("tag", new ClrFunction(engine, "tag", (_, _) => value));

        Assert.Throws<NotSupportedException>(() => engine.Evaluate("tag`text`", scope));
        Assert.Null(engine.Advanced.CurrentInvocationScope);
    }
}
