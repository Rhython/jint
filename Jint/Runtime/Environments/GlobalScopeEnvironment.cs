using Jint.Native;
using Jint.Native.Object;

namespace Jint.Runtime.Environments;

/// <summary>
/// The property anchor captured by scoped script code. Declaration cells and global this are
/// fixed at creation; reaching the property root resolves the calling activation's scope.
/// </summary>
internal sealed class GlobalScopeEnvironment : GlobalEnvironment
{
    internal GlobalScopeEnvironment(Engine engine, JsScope scope) : base(engine, scope.GlobalObject)
    {
    }

    protected override ObjectInstance GlobalPropertyObject => _engine.ExecutionContext.InvocationScope?.GlobalObject
        ?? throw new InvalidOperationException("Scoped script code requires an invocation scope.");
}
