using System;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;

namespace Jint.Tests.PublicInterface;

public class HostObjectSealArrayTests
{
    [Fact]
    public void LengthNoOpDefinitionNormalizesNegativeZero()
    {
        var engine = CreateEngine();
        engine.Execute("var a = []; seal(a)");
        engine.Evaluate("Reflect.defineProperty(a, 'length', { value: -0 }) && a.length === 0").AsBoolean().Should().BeTrue();
        engine.Execute("var o = { x: 0 }; seal(o)");
        AssertTypeError(engine, "Reflect.defineProperty(o, 'x', { value: -0 })");
    }

    [Theory]
    [InlineData("a.length = value")]
    [InlineData("Reflect.set({}, 'length', value, a)")]
    public void SameLengthAssignmentStillThrowsWhenConversionSealsReceiver(string operation)
    {
        var engine = CreateEngine();
        engine.Execute("var a = [1, 2]; var value = { valueOf() { seal(a); return 2; } }");
        AssertTypeError(engine, operation);
        engine.Evaluate("a.length === 2 && a[0] === 1 && a[1] === 2").AsBoolean().Should().BeTrue();
        engine.Evaluate("Reflect.defineProperty(a, 'length', { value: '2' })").AsBoolean().Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IndexAndLengthAssignmentsThrowInBothExecutionModes(bool strict)
    {
        var engine = CreateEngine();
        engine.Execute("var a = [3, 1, 2]; seal(a);");
        var prefix = strict ? "'use strict'; " : "";

        foreach (var assignment in new[] { "a[0] = 9", "a[0] = 3", "a[3] = 9", "a.length = 1", "a.length = 3" })
        {
            AssertTypeError(engine, prefix + assignment);
            engine.Evaluate("a.join(',')").AsString().Should().Be("3,1,2");
            engine.Evaluate("a.length").AsNumber().Should().Be(3);
        }
    }

    [Theory]
    [InlineData("a.push(9)")]
    [InlineData("a.push()")]
    [InlineData("a.pop()")]
    [InlineData("a.shift()")]
    [InlineData("a.unshift(9)")]
    [InlineData("a.fill(9)")]
    [InlineData("a.copyWithin(0, 1)")]
    [InlineData("a.reverse()")]
    [InlineData("a.sort()")]
    [InlineData("a.splice(0, 1, 9)")]
    public void ArrayMutatorsCannotChangeSealedStorage(string operation)
    {
        var engine = CreateEngine();
        engine.Execute("var a = [3, 1, 2]; seal(a);");

        AssertTypeError(engine, operation);

        engine.Evaluate("a.join(',')").AsString().Should().Be("3,1,2");
        engine.Evaluate("a.length").AsNumber().Should().Be(3);
    }

    [Fact]
    public void HostIndexersPushAndPopRespectProtection()
    {
        var engine = CreateEngine();
        var array = (JsArray) engine.Evaluate("[3, 1, 2]");
        engine.Advanced.SealObject(array);

        Assert.Throws<JavaScriptException>(() => array[0] = JsNumber.Create(9));
        Assert.Throws<JavaScriptException>(() => array[(uint) 3] = JsNumber.Create(9));
        Assert.Throws<JavaScriptException>(() => array.Push(JsNumber.Create(9)));
        Assert.Throws<JavaScriptException>(() => array.Push(new JsValue[] { JsNumber.Create(9) }));
        Assert.Throws<JavaScriptException>(() => array.Pop());

        array.ToArray().Select(value => value.AsNumber()).Should().Equal(3, 1, 2);
    }

    [Fact]
    public void NoOpDefinitionsAndAbsentDeletionsRemainValid()
    {
        var engine = CreateEngine();
        engine.Execute("var a = [3, 1, 2]; seal(a);");

        engine.Evaluate("Object.defineProperty(a, '0', Object.getOwnPropertyDescriptor(a, '0')) === a").AsBoolean().Should().BeTrue();
        engine.Evaluate("Object.defineProperty(a, 'length', Object.getOwnPropertyDescriptor(a, 'length')) === a").AsBoolean().Should().BeTrue();
        engine.Evaluate("Object.defineProperty(a, '0', {}) === a").AsBoolean().Should().BeTrue();
        engine.Evaluate("delete a[99]").AsBoolean().Should().BeTrue();
        engine.Evaluate("a.fill(9, 1, 1) === a").AsBoolean().Should().BeTrue();
        engine.Evaluate("a.copyWithin(0, 3) === a").AsBoolean().Should().BeTrue();

        AssertTypeError(engine, "delete a[0]");
        AssertTypeError(engine, "Object.defineProperty(a, '0', {value: 9})");
        AssertTypeError(engine, "Object.defineProperty(a, 'length', {value: 1})");
        engine.Evaluate("a.join(',')").AsString().Should().Be("3,1,2");
    }

    [Theory]
    [InlineData("a.fill(9, {valueOf() { seal(a); return 0; }})")]
    [InlineData("a.fill(9, 0, {valueOf() { seal(a); return 3; }})")]
    [InlineData("a.copyWithin({valueOf() { seal(a); return 0; }}, 1)")]
    [InlineData("a.copyWithin(0, {valueOf() { seal(a); return 1; }})")]
    [InlineData("a.copyWithin(0, 1, {valueOf() { seal(a); return 3; }})")]
    [InlineData("a.splice({valueOf() { seal(a); return 0; }}, 1, 9)")]
    [InlineData("a.splice(0, {valueOf() { seal(a); return 1; }}, 9)")]
    [InlineData("a.sort((x, y) => { seal(a); return x - y; })")]
    public void SealDuringUserCodeStopsSubsequentArrayWrites(string operation)
    {
        var engine = CreateEngine();
        engine.Execute("var a = [3, 1, 2];");

        AssertTypeError(engine, operation);

        engine.Advanced.IsObjectSealed((ObjectInstance) engine.GetValue("a")).Should().BeTrue();
        engine.Evaluate("a.join(',')").AsString().Should().Be("3,1,2");
        engine.Evaluate("a.length").AsNumber().Should().Be(3);
    }

    [Fact]
    public void WarmIndexWriteCannotRetainPermissionAfterSeal()
    {
        var engine = CreateEngine();
        engine.Execute("var a = [3, 1, 2]; function write(v) { a[0] = v; } for (var i = 0; i < 20; i++) write(3); seal(a);");

        AssertTypeError(engine, "write(9)");

        engine.Evaluate("a.join(',')").AsString().Should().Be("3,1,2");
    }

    private static Engine CreateEngine()
    {
        var engine = new Engine(options => options.TimeoutInterval(TimeSpan.FromSeconds(3)));
        engine.SetValue("seal", new Func<ObjectInstance, ObjectInstance>(engine.Advanced.SealObject));
        return engine;
    }

    private static void AssertTypeError(Engine engine, string script)
    {
        var exception = Assert.Throws<JavaScriptException>(() => engine.Execute(script));
        exception.Error.Get("name").AsString().Should().Be("TypeError");
    }
}
