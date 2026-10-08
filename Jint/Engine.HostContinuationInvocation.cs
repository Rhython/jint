using System.Threading;
using Jint.Native;
using Jint.Native.Function;
using Jint.Native.Object;
using Jint.Runtime;
using Jint.Runtime.Continuations;

namespace Jint;

public sealed partial class Engine
{
    /// <summary>
    /// Calls an existing ordinary script function on this Engine's owner thread. Arguments are
    /// copied at entry; object values and the function's closure remain shared by identity.
    /// </summary>
    public Task<JsValue> InvokeWithHostContinuationsAsync(
        JsValue function,
        JsValue thisObject,
        JsValue[] arguments,
        IHostContinuationScheduler scheduler,
        CancellationToken cancellationToken = default)
        => InvokeWithHostContinuationsAsync(function, thisObject, arguments, scheduler,
            static (_, value) => value, cancellationToken);

    /// <summary>
    /// Calls a script function and converts its completion on the owner thread before publishing
    /// the result. Async, generator, bound, native functions and class constructors are rejected.
    /// </summary>
    public Task<TResult> InvokeWithHostContinuationsAsync<TResult>(
        JsValue function,
        JsValue thisObject,
        JsValue[] arguments,
        IHostContinuationScheduler scheduler,
        Func<Engine, JsValue, TResult> completionConverter,
        CancellationToken cancellationToken = default)
    {
        ValidateHostContinuationStart(scheduler, functionInvocation: true);
        if (_isDebugMode || !_eventLoop.IsEmpty)
        {
            Throw.InvalidOperationException("Function continuation runs require debugging disabled and an empty microtask queue.");
        }
        if (arguments is null) Throw.ArgumentNullException(nameof(arguments));
        if (completionConverter is null) Throw.ArgumentNullException(nameof(completionConverter));
        ValidateContinuationValue(function);
        ValidateContinuationValue(thisObject);
        if (function is not ScriptFunction { CanUseHostContinuation: true })
        {
            Throw.NotSupportedException("Only ordinary non-async, non-generator script functions can be invoked with host continuations.");
        }
        var snapshot = (JsValue[]) arguments.Clone();
        foreach (var argument in snapshot) ValidateContinuationValue(argument);
        object? ConvertCompletion(Engine engine, JsValue value) => completionConverter(engine, value);
        var run = new HostContinuationRun(this, scheduler, (ScriptFunction) function,
            thisObject, snapshot, ConvertCompletion, cancellationToken);
        RegisterHostContinuationRun(run);
        RunHostContinuationSlice(run, initial: true);
        return CastHostContinuationCompletion<TResult>(run);
    }

    private void VerifySharedModuleAccess()
    {
        VerifyHostContinuationThreadAccess();
        if (_activeHostContinuationRun is not null)
            Throw.InvalidOperationException("Module mutation/import requires the idle initialization phase.");
    }

    internal void VerifyModuleRecordAccess()
    {
        VerifyHostContinuationThreadAccess();
        if (_activeHostContinuationRun?.IsFunctionInvocation == true)
            Throw.InvalidOperationException("Module initialization requires the open initialization phase.");
    }

    internal void VerifyDynamicImportAllowed()
    {
        VerifyHostContinuationThreadAccess();
        RejectSharedRunAsyncBoundary();
    }

    internal void RejectSharedRunAsyncBoundary()
    {
        if (_activeHostContinuationRun?.Function is not null)
        {
            Throw.TypeError(Realm, "Promise, async and generator execution cannot be mixed with a shared function continuation run.");
        }
    }

    internal void ValidateContinuationValue(JsValue value)
    {
        if (value is null) Throw.ArgumentNullException(nameof(value));
        if (value is ObjectInstance instance && !ReferenceEquals(instance.Engine, this))
        {
            Throw.InvalidOperationException("Host-continuation values must belong to this Engine.");
        }
    }
}
