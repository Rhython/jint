#nullable enable

using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime.Interop;

namespace Jint.Tests.Runtime;

/// <summary>
/// A call site whose arguments are all literals hands its cached array straight to the callee. That array must be
/// a real <see cref="JsValue"/>[]: a host that takes a span of it would otherwise get an
/// <see cref="ArrayTypeMismatchException"/>, and under NativeAOT enumerating it through <c>IEnumerable&lt;JsValue&gt;</c>
/// ends the process.
/// </summary>
public class ConstantArgumentArrayTests
{
    [Theory]
    [InlineData("f()", 0)]
    [InlineData("f(1)", 1)]
    [InlineData("f(1, 'x', null, true)", 4)]
    [InlineData("o.f(1, 2)", 2)]
    [InlineData("f(1, 1 + 1)", 2)]
    [InlineData("f(...[1, 2, 3])", 3)]
    public void HostFunctionReceivesRealArgumentArray(string call, int count)
    {
        var engine = new Engine();
        var function = new ClrFunction(engine, "f", static (_, arguments) =>
        {
            arguments.GetType().Should().Be(typeof(JsValue[]));
            return arguments.AsSpan().Length;
        });
        engine.SetValue("f", function);
        engine.Execute("var o = { f: f };");

        // the second evaluation goes through the already initialized call site
        for (var i = 0; i < 2; i++)
        {
            engine.Evaluate(call).AsNumber().Should().Be(count);
        }
    }

    [Theory]
    [InlineData("new C()", 0)]
    [InlineData("new C(1, 2)", 2)]
    [InlineData("new (class extends C { constructor() { super(1, 2, 3); } })()", 3)]
    public void HostConstructorReceivesRealArgumentArray(string call, int count)
    {
        var engine = new Engine();
        var constructor = new RecordingConstructor(engine);
        engine.SetValue("C", constructor);

        engine.Evaluate(call);

        constructor.Received!.GetType().Should().Be(typeof(JsValue[]));
        constructor.Received.Length.Should().Be(count);
    }

    private sealed class RecordingConstructor : Constructor
    {
        public RecordingConstructor(Engine engine) : base(engine, "C")
        {
            Set("prototype", new JsObject(engine));
        }

        public JsValue[]? Received { get; private set; }

        public override ObjectInstance Construct(JsValue[] arguments, JsValue newTarget)
        {
            Received = arguments;
            return new JsObject(Engine);
        }
    }
}
