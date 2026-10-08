#nullable enable
#pragma warning disable xUnit1031
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Modules;

namespace Jint.Tests.PublicInterface;

public sealed partial class HostSharedRuntimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlainAssignmentPreservesHostStringMaterializationOrder(bool continuation)
    {
        using var host = new Fixture();
        var calls = 0;
        host.Engine.Execute("var s = ''; s += 'a';");
        host.Engine.SetValue("part", new CallbackString(() => { calls++; host.Engine.SetValue("s", "changed"); }));
        var entry = host.Engine.Evaluate("(() => {s = s + part; return s;})");
        var result = continuation ? host.Start(entry, JsValue.Undefined, []).GetAwaiter().GetResult()
            : host.Engine.Invoke(entry).AsString();
        Assert.Equal("ax", result);
        Assert.Equal("ax", host.Engine.GetValue("s").AsString());
        Assert.Equal(1, calls);
    }

    private sealed class RetainedModuleLoader(string source, bool synthetic = false) : IModuleLoader
    {
        internal Jint.Runtime.Modules.Module? Record { get; private set; }
        public ResolvedSpecifier Resolve(string? location, ModuleRequest request)
            => new(request, request.Specifier, null, SpecifierType.Bare);
        public Jint.Runtime.Modules.Module LoadModule(Engine engine, ResolvedSpecifier resolved)
        {
            Record = synthetic ? ModuleFactory.BuildJsonModule(engine, resolved, source)
                : ModuleFactory.BuildSourceTextModule(engine, resolved, source);
            return Record;
        }
    }

    private sealed class CallbackString(Action callback) : JsString("x")
    {
        public override string ToString()
        {
            callback();
            return "x";
        }
    }
}
