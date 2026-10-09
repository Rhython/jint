using System.Threading;
using Jint.Native;
using Jint.Native.Function;
using Jint.Native.Object;
using Jint.Runtime;
using Jint.Runtime.Continuations;
using Jint.Runtime.Environments;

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
        EnsureExplicitScopeEntry();
        return InvokeWithHostContinuationsCore(function, thisObject, arguments, null,
            scheduler, completionConverter, cancellationToken);
    }

    /// <summary>
    /// Calls an ordinary script function with an explicit invocation scope. Each suspended run
    /// keeps its own scope until conversion and owner cleanup finish.
    /// </summary>
    public Task<JsValue> InvokeWithHostContinuationsAsync(
        JsValue function,
        JsValue thisObject,
        JsValue[] arguments,
        JsScope scope,
        IHostContinuationScheduler scheduler,
        CancellationToken cancellationToken = default)
        => InvokeWithHostContinuationsAsync(function, thisObject, arguments, scope, scheduler,
            static (_, value) => value, cancellationToken);

    /// <summary>
    /// Calls a script function with an explicit invocation scope and converts its completion
    /// within that scope's owner-thread entry envelope.
    /// </summary>
    public Task<TResult> InvokeWithHostContinuationsAsync<TResult>(
        JsValue function,
        JsValue thisObject,
        JsValue[] arguments,
        JsScope scope,
        IHostContinuationScheduler scheduler,
        Func<Engine, JsValue, TResult> completionConverter,
        CancellationToken cancellationToken = default)
    {
        ValidateInvocationScope(scope);
        return InvokeWithHostContinuationsCore(function, thisObject, arguments, scope,
            scheduler, completionConverter, cancellationToken);
    }

    private Task<TResult> InvokeWithHostContinuationsCore<TResult>(
        JsValue function,
        JsValue thisObject,
        JsValue[] arguments,
        JsScope? scope,
        IHostContinuationScheduler scheduler,
        Func<Engine, JsValue, TResult> completionConverter,
        CancellationToken cancellationToken)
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
        if (scope is null && ((ScriptFunction) function)._globalBindingMode == GlobalBindingMode.InvocationScope)
        {
            Throw.InvalidOperationException("A dynamic script function requires an explicit invocation scope.");
        }
        if (scope is not null)
        {
            InvocationScopeProfile.Validate((Node) ((ScriptFunction) function).FunctionDeclaration!, this);
        }
        var snapshot = (JsValue[]) arguments.Clone();
        foreach (var argument in snapshot) ValidateContinuationValue(argument);
        object? ConvertCompletion(Engine engine, JsValue value) => completionConverter(engine, value);
        var run = new HostContinuationRun(this, scheduler, (ScriptFunction) function,
            thisObject, snapshot, scope, ConvertCompletion, cancellationToken);
        RegisterHostContinuationRun(run);
        RunHostContinuationSlice(run, initial: true);
        return CastHostContinuationCompletion<TResult>(run);
    }

    private void VerifySharedModuleAccess()
    {
        EnsureExplicitScopeEntry();
        VerifyHostContinuationThreadAccess();
        if (_activeHostContinuationRun is not null)
            Throw.InvalidOperationException("Module mutation/import requires the idle initialization phase.");
    }

    internal void VerifyModuleRecordAccess()
    {
        EnsureExplicitScopeEntry();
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
        if (_activeHostContinuationRun?.Function is not null
            || (HasHostContinuationRuns && _synchronousScopeEntryDepth != 0))
        {
            Throw.TypeError(Realm, "Promise, async and generator execution cannot be mixed with a shared function continuation run or its synchronous scoped initialization.");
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
