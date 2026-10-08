using Jint.Native;

namespace Jint.Tests.Runtime;

public class InvocationScopeOptimizationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LexicalBridgeCannotMutateInheritedRopeBeforeOverlayWrite(bool staticAnalysis)
    {
        var engine = new Engine();
        engine.Execute("var text='a'; text+='b'; function append(o){ o.text += 'c'; }");
        var scope = engine.Advanced.CreateScope();
        var script = Engine.PrepareScript("append(globalThis); text;",
            options: new ScriptPreparationOptions { StaticAnalysis = staticAnalysis });
        engine.Evaluate(script, scope).AsString().Should().Be("abc");
        engine.GetValue("text").AsString().Should().Be("ab");
        scope.GlobalObject.HasOwnProperty("text").Should().BeTrue();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void PreparedUndefinedResolvesPerInvocationWithoutChangingLegacy(bool staticAnalysis, bool legacyFirst)
    {
        var engine = new Engine();
        var scope = engine.Advanced.CreateScope();
        engine.SetValue("undefined", JsNumber.Create(7), scope);
        engine.SetValue("x", JsNumber.Create(7), scope);
        engine.SetValue("x", JsNumber.Create(7));
        var prepared = Engine.PrepareScript("""
            [undefined, typeof undefined, x === undefined, undefined === x,
             x !== undefined, undefined !== x, x == undefined, undefined == x,
             x != undefined, undefined != x, globalThis.undefined,
             (function(undefined) { return undefined === 11 && undefined == 11; })(11),
             (function() { var undefined = 13; return undefined === 13; })(),
             (function() { if (x === undefined) return 'same'; return 'different'; })()
            ].join('|');
            """, options: new ScriptPreparationOptions { StaticAnalysis = staticAnalysis });

        const string legacy = "|undefined|false|false|true|true|false|false|true|true||true|true|different";
        const string scoped = "7|number|true|true|false|false|true|true|false|false|7|true|true|same";
        if (legacyFirst)
        {
            engine.Evaluate(prepared).AsString().Should().Be(legacy);
        }

        for (var iteration = 0; iteration < 3; iteration++)
        {
            engine.Evaluate(prepared, scope).AsString().Should().Be(scoped);
            engine.Evaluate(prepared).AsString().Should().Be(legacy);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PreparedWritesAlternateScopesAfterLegacyCachesAreWarm(bool staticAnalysis)
    {
        var engine = new Engine().SetValue("counter", 100);
        var a = engine.Advanced.CreateScope();
        var b = engine.Advanced.CreateScope();
        engine.SetValue("counter", JsNumber.Create(10), a);
        engine.SetValue("counter", JsNumber.Create(20), b);
        var prepared = Engine.PrepareScript("counter += 2; ++counter; counter = counter + 1; globalThis.counter;",
            options: new ScriptPreparationOptions { StaticAnalysis = staticAnalysis });

        engine.Evaluate(prepared).AsNumber().Should().Be(104);
        for (var iteration = 1; iteration <= 3; iteration++)
        {
            engine.Evaluate(prepared, a).AsNumber().Should().Be(10 + iteration * 4);
            engine.Evaluate(prepared, b).AsNumber().Should().Be(20 + iteration * 4);
            engine.GetValue("counter").AsNumber().Should().Be(104);
        }
        engine.Evaluate(prepared).AsNumber().Should().Be(108);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ScopedAppendCopiesInheritedAndLocallyAliasedRope(bool staticAnalysis)
    {
        var engine = new Engine();
        engine.Evaluate("var text = 'a'; text += 'b';");
        var parentRope = engine.GetValue("text");
        var scope = engine.Advanced.CreateScope();
        engine.SetValue("alias", parentRope, scope);
        var prepared = Engine.PrepareScript("""
            text += 'c';
            var local = (function() { var value = alias; value += 'd'; return value; })();
            var argument = (function(value) { value += 'e'; return value; })(alias);
            [text, local, argument, alias].join('|');
            """, options: new ScriptPreparationOptions { StaticAnalysis = staticAnalysis });

        engine.Evaluate(prepared, scope).AsString().Should().Be("abc|abd|abe|ab");
        parentRope.AsString().Should().Be("ab");
        engine.GetValue("text").AsString().Should().Be("ab");
        engine.GetValue("text", scope).AsString().Should().Be("abc");
    }

    [Fact]
    public void ScopedUndefinedFusionEvaluatesBothOperandsInSourceOrder()
    {
        var engine = new Engine();
        var scope = engine.Advanced.CreateScope();
        engine.Evaluate("""
            var order = '';
            Object.defineProperty(globalThis, 'undefined', { get() { order += 'u'; return 9; } });
            Object.defineProperty(globalThis, 'x', { get() { order += 'x'; return 9; } });
            var strict = undefined === x;
            var loose = x == undefined;
            [strict, loose, order].join('|');
            """, scope).AsString().Should().Be("true|true|uxxu");
    }
}
