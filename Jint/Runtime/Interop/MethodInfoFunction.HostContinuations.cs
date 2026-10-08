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
    {
        var run = _engine.ActiveHostContinuationRun;
        var returnType = (resolvedMethod as MethodInfo)?.ReturnType;
        var scopedAwaitable = _engine.InvocationScopeInput is not null && HostAwaitableAdapter.IsAwaitableReturnType(returnType);
        if (scopedAwaitable
            && (run is null || hostFrame is null || method.IsStatic || method.IsExtensionMethod))
        {
            Throw.Error(_engine,
                "A declared asynchronous CLR method requires a direct host-continuation call with an explicit scope. Synchronous scoped entries and native callbacks cannot start the operation.");
        }
        if (run is null || method.IsStatic || method.IsExtensionMethod)
        {
            return null;
        }

        // A typed object converter can own the Task value's conversion, but does not
        // authorize starting the declared I/O at a forbidden scoped effect boundary.
        if (scopedAwaitable) VerifyAwaitableEffectBoundary(run, hostFrame);

        if (_engine._objectConverterTypeFilter?.Claims(returnType) == true)
        {
            // 注册的 converter 可能接管 awaitable 本体时，完整保留普通转换路径。
            return null;
        }
        var adapter = HostAwaitableAdapter.ForReturnType(returnType);
        if (adapter is null)
        {
            if (_engine.InvocationScopeInput is not null && HostAwaitableAdapter.IsAwaitableReturnType(returnType))
            {
                Throw.Error(_engine, "This declared awaitable type is not supported by implicit host continuations.");
            }
            return null;
        }

        if (!scopedAwaitable) VerifyAwaitableEffectBoundary(run, hostFrame);
        if (adapter.ReturnsJavaScriptValue)
        {
            Throw.TypeError(_engine.Realm,
                "An implicit asynchronous CLR method must return CLR data, not JsValue. Use an explicit host-continuation result converter for JavaScript values.");
        }

        return adapter;
    }

    private void VerifyAwaitableEffectBoundary(HostContinuationRun run, HostContinuationFrame? hostFrame)
    {
        run.VerifyOwnerThread();
        if (hostFrame is null
            || !ReferenceEquals(hostFrame.Run, run)
            || !ReferenceEquals(_engine.ExecutionContext.Suspendable, hostFrame)
            || hostFrame.IsSuspended
            || run.IsCompleted)
        {
            Throw.Error(_engine,
                "An implicit asynchronous CLR method can only be called from a direct synchronous host-continuation call chain. Native callbacks, getters, async functions, generators, call, apply and bind are not supported.");
        }
        hostFrame!.VerifyEffectAllowed();
    }

    private JsValue ConvertMethodResult(
        object? result,
        Type? returnType,
        HostAwaitableAdapter? adapter,
        HostContinuationFrame? hostFrame)
    {
        if (adapter is null)
        {
            return FromObjectWithType(Engine, result, returnType);
        }

        var pending = adapter.Observe(_engine, result);
        var operation = hostFrame!.Run.BeginOperation(pending, adapter.ConvertResult);
        hostFrame.SetPendingOperation(operation);
        return Undefined;
    }
}
