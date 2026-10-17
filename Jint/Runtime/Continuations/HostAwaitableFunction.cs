using System.Reflection;
using Jint.Native;
using Jint.Native.Function;
using Jint.Runtime.Descriptors;

namespace Jint.Runtime.Continuations;

/// <summary>
/// A host function whose body is an arbitrary host delegate with a declared CLR return type, called
/// exactly like a reflected CLR instance method of that return type: a declared
/// <c>Task</c>/<c>Task&lt;T&gt;</c>/<c>ValueTask</c>/<c>ValueTask&lt;T&gt;</c> is taken over by the implicit
/// host-continuation runtime through the same <see cref="HostAwaitableAdapter"/> admission, and every
/// other result is converted with <see cref="JsValue.FromObjectWithType"/>.
/// </summary>
/// <remarks>
/// Created through <see cref="Engine.AdvancedOperations.CreateHostAwaitableFunction{TResult}"/>.
/// A <see cref="JavaScriptException"/> thrown by the delegate propagates unchanged; any other exception
/// is handled like a reflected method body's, through <see cref="Options.InteropOptions.ExceptionHandler"/>.
/// </remarks>
internal sealed class HostAwaitableFunction : Function
{
    private readonly Func<JsValue, JsValue[], object?> _invoke;
    private readonly Type _returnType;

    internal HostAwaitableFunction(
        Engine engine,
        string name,
        Type returnType,
        Func<JsValue, JsValue[], object?> invoke,
        int length)
        : base(engine, engine.Realm, JsString.CachedCreate(name))
    {
        _invoke = invoke;
        _returnType = returnType;
        _prototype = engine.Realm.Intrinsics.Function.PrototypeObject;
        _length = PropertyDescriptor.AllForbiddenDescriptor.ForNumber(length);
    }

    protected internal override JsValue Call(JsValue thisObject, JsCallArguments arguments)
        => CallCore(thisObject, arguments, hostFrame: null);

    // 只有保存了恢复位置的调用表达式可以传入 frame，native 转调不能继承外层调用的准入。
    internal JsValue CallWithHostContinuation(JsValue thisObject, JsCallArguments arguments, HostContinuationFrame hostFrame)
        => CallCore(thisObject, arguments, hostFrame);

    private JsValue CallCore(JsValue thisObject, JsCallArguments arguments, HostContinuationFrame? hostFrame)
    {
        var adapter = HostAwaitableAdapter.ForHostCall(_engine, _returnType, instanceMethod: true, hostFrame);

        object? result;
        try
        {
            result = _invoke(thisObject, arguments);
        }
        catch (JavaScriptException exception)
        {
            // the delegate converts its own arguments and raises script errors such as TypeError itself
            _engine.CheckAmortizedConstraintsAtHostBoundary();
            _engine.ActiveHostContinuationRun?.ReportFailure(HostContinuationFailurePhase.Operation, exception);
            throw;
        }
        catch (Exception exception)
        {
            _engine.CheckAmortizedConstraintsAtHostBoundary();
            Throw.MeaningfulException(_engine, new TargetInvocationException(exception));
            throw;
        }

        // conversion before the check so an awaitable result gets its continuation attached
        var value = HostAwaitableAdapter.CompleteHostCall(_engine, result, _returnType, adapter, hostFrame);
        _engine.CheckAmortizedConstraintsAtHostBoundary();
        return value;
    }
}
