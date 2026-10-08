using Jint.Native;
using Jint.Runtime;

namespace Jint.Tests.PublicInterface;

public class HostScopeSealTests
{
    [Fact]
    public void SealedScopeParentStillAllowsChildOverlaysWithoutInvokingItsSetter()
    {
        var engine = new Engine();
        var parent = engine.Advanced.CreateScope();
        engine.SetValue("parent", parent.GlobalObject);
        engine.Execute("""
            var reads = 0, writes = 0;
            Object.defineProperties(parent, {
                x: { value: 1, writable: true, configurable: true },
                readonly: { value: 2, writable: false, configurable: true },
                accessor: {
                    get() { ++reads; return this === parent ? 3 : 4; },
                    set(v) { ++writes; }, configurable: true
                }
            });
            """);

        engine.Advanced.SealObject(parent.GlobalObject).Should().BeSameAs(parent.GlobalObject);
        engine.Advanced.IsObjectSealed(parent.GlobalObject).Should().BeTrue();
        engine.GetValue("reads").AsNumber().Should().Be(0);
        var child = engine.Advanced.CreateScope(parent.GlobalObject);
        child.GlobalObject.Get("accessor").AsNumber().Should().Be(4);
        child.GlobalObject.Set("x", JsNumber.Create(10), child.GlobalObject).Should().BeTrue();
        child.GlobalObject.Set("readonly", JsNumber.Create(20), child.GlobalObject).Should().BeTrue();
        parent.GlobalObject.Set("accessor", JsNumber.Create(30), child.GlobalObject).Should().BeTrue();
        child.GlobalObject.Get("accessor").AsNumber().Should().Be(30);
        engine.GetValue("writes").AsNumber().Should().Be(0);
        parent.GlobalObject.Get("x").AsNumber().Should().Be(1);
        parent.GlobalObject.Get("readonly").AsNumber().Should().Be(2);
        child.GlobalObject.Delete("x").Should().BeTrue();
        child.GlobalObject.Get("x").AsNumber().Should().Be(1);

        Assert.Throws<JavaScriptException>(() => parent.GlobalObject.Set("x", JsNumber.Create(1), parent.GlobalObject));
        engine.Advanced.SealObject(child.GlobalObject);
        Assert.Throws<JavaScriptException>(() => child.GlobalObject.Set("x", JsNumber.Create(2), child.GlobalObject));
        Assert.Throws<JavaScriptException>(() => parent.GlobalObject.Set("accessor", JsNumber.Create(3), child.GlobalObject));
        engine.GetValue("writes").AsNumber().Should().Be(0);
    }

    [Fact]
    public void ScopeSealProtectsOnlyTheSelectedObject()
    {
        var engine = new Engine();
        var parent = engine.Advanced.CreateScope();
        var nested = engine.Evaluate("({ value: 1 })").AsObject();
        parent.GlobalObject.Set("nested", nested, parent.GlobalObject);
        engine.Advanced.SealObject(parent.GlobalObject);
        var child = engine.Advanced.CreateScope(parent.GlobalObject);
        child.GlobalObject.Get("nested").Should().BeSameAs(nested);
        nested.Set("value", JsNumber.Create(2), nested).Should().BeTrue();
        parent.GlobalObject.Get("nested").AsObject().Get("value").AsNumber().Should().Be(2);
        engine.Advanced.SealObject(nested);
        Assert.Throws<JavaScriptException>(() => nested.Set("value", JsNumber.Create(3), nested));
    }
}
