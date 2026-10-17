using System.Reflection;
using Jint.Native;
using Jint.Runtime.Continuations;

namespace Jint.Runtime.Interop;

internal sealed partial class MethodInfoFunction
{
    internal JsValue CallWithHostContinuation(
        JsValue thisObject,
        JsCallArguments arguments,
        HostContinuationFrame hostFrame)
        => CallCore(thisObject, arguments, hostFrame);

    private HostAwaitableAdapter? GetHostContinuationAdapter(
        MethodDescriptor method,
        MethodBase resolvedMethod,
        HostContinuationFrame? hostFrame)
        => HostAwaitableAdapter.ForHostCall(
            _engine,
            (resolvedMethod as MethodInfo)?.ReturnType,
            instanceMethod: !method.IsStatic && !method.IsExtensionMethod,
            hostFrame);

    private JsValue ConvertMethodResult(
        object? result,
        Type? returnType,
        HostAwaitableAdapter? adapter,
        HostContinuationFrame? hostFrame)
        => HostAwaitableAdapter.CompleteHostCall(_engine, result, returnType, adapter, hostFrame);
}
