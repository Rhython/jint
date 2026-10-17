using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Jint.Native;

namespace Jint.Runtime.Continuations;

/// <summary>
/// 按方法声明的返回类型提取 CLR 异步结果，不创建 Promise，也不保存 Engine 状态。
/// </summary>
internal sealed class HostAwaitableAdapter
{
    private static readonly ConcurrentDictionary<Type, HostAwaitableAdapter> _adapters = new();
    private readonly Type? _resultType;
    private readonly MethodInfo? _asTask;
    private readonly PropertyInfo? _resultProperty;
    private readonly bool _isValueTask;

    // ForReturnType admits only these exact framework definitions, using already-existing
    // closed host return types. Root the two extraction members here rather than requiring
    // hosts to preserve all members of each awaitable return type.
    [DynamicDependency(nameof(Task<object>.Result), typeof(Task<>))]
    [DynamicDependency(nameof(ValueTask<object>.AsTask), typeof(ValueTask<>))]
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification =
        "ForReturnType admits only exact Task<T>/ValueTask<T> definitions. DynamicDependency preserves Task<T>.Result and ValueTask<T>.AsTask; no other return-type member is reflected.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification =
        "The only reflected MethodInfo.ReturnType is the preserved ValueTask<T>.AsTask method's Task<T> return type; Task<T>.Result is explicitly preserved by DynamicDependency.")]
    private HostAwaitableAdapter(Type returnType)
    {
        _isValueTask = returnType == typeof(ValueTask)
            || (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(ValueTask<>));
        if (returnType.IsGenericType)
        {
            _resultType = returnType.GetGenericArguments()[0];
            if (_isValueTask)
            {
                _asTask = returnType.GetMethod(nameof(ValueTask<object>.AsTask), Type.EmptyTypes);
                if (_asTask is null)
                {
                    Throw.NotSupportedException($"The preserved AsTask member for {returnType} is unavailable.");
                }
                _resultProperty = _asTask.ReturnType.GetProperty(nameof(Task<object>.Result));
            }
            else
            {
                _resultProperty = returnType.GetProperty(nameof(Task<object>.Result));
            }
            if (_resultProperty is null)
            {
                Throw.NotSupportedException($"The preserved Result member for {returnType} is unavailable.");
            }
        }
    }

    internal bool ReturnsJavaScriptValue =>
        _resultType is not null && typeof(JsValue).IsAssignableFrom(_resultType);

    internal static bool IsAwaitableReturnType(Type? returnType)
    {
        if (returnType is not null && typeof(Task).IsAssignableFrom(returnType)) return true;
        if (returnType == typeof(ValueTask)) return true;
        if (returnType?.IsGenericType != true) return false;
        var definition = returnType.GetGenericTypeDefinition();
        return definition == typeof(Task<>) || definition == typeof(ValueTask<>);
    }

    /// <summary>
    /// Decides, before the host body runs, whether a call whose declared return type is
    /// <paramref name="returnType"/> is taken over by the implicit host-continuation runtime.
    /// Shared by reflected CLR methods and <see cref="HostAwaitableFunction"/> so both apply the
    /// same admission, scope, frame and effect checks. <paramref name="instanceMethod"/> is
    /// <see langword="false"/> for a static or extension method, which never suspends.
    /// </summary>
    internal static HostAwaitableAdapter? ForHostCall(
        Engine engine,
        Type? returnType,
        bool instanceMethod,
        HostContinuationFrame? hostFrame)
    {
        var run = engine.ActiveHostContinuationRun;
        var scopedAwaitable = engine.InvocationScopeInput is not null && IsAwaitableReturnType(returnType);
        if (scopedAwaitable
            && (run is null || hostFrame is null || !instanceMethod))
        {
            Throw.Error(engine,
                "A declared asynchronous CLR method requires a direct host-continuation call with an explicit scope. Synchronous scoped entries and native callbacks cannot start the operation.");
        }
        if (run is null || !instanceMethod)
        {
            return null;
        }

        // A typed object converter can own the Task value's conversion, but does not
        // authorize starting the declared I/O at a forbidden scoped effect boundary.
        if (scopedAwaitable) VerifyAwaitableEffectBoundary(engine, run, hostFrame);

        if (engine._objectConverterTypeFilter?.Claims(returnType) == true)
        {
            // 注册的 converter 可能接管 awaitable 本体时，完整保留普通转换路径。
            return null;
        }
        var adapter = ForReturnType(returnType);
        if (adapter is null)
        {
            if (engine.InvocationScopeInput is not null && IsAwaitableReturnType(returnType))
            {
                Throw.Error(engine, "This declared awaitable type is not supported by implicit host continuations.");
            }
            return null;
        }

        if (!scopedAwaitable) VerifyAwaitableEffectBoundary(engine, run, hostFrame);
        if (adapter.ReturnsJavaScriptValue)
        {
            Throw.TypeError(engine.Realm,
                "An implicit asynchronous CLR method must return CLR data, not JsValue. Use an explicit host-continuation result converter for JavaScript values.");
        }

        return adapter;
    }

    private static void VerifyAwaitableEffectBoundary(Engine engine, HostContinuationRun run, HostContinuationFrame? hostFrame)
    {
        run.VerifyOwnerThread();
        if (hostFrame is null
            || !ReferenceEquals(hostFrame.Run, run)
            || !ReferenceEquals(engine.ExecutionContext.Suspendable, hostFrame)
            || hostFrame.IsSuspended
            || run.IsCompleted)
        {
            Throw.Error(engine,
                "An implicit asynchronous CLR method can only be called from a direct synchronous host-continuation call chain. Native callbacks, getters, async functions, generators, call, apply and bind are not supported.");
        }
        hostFrame!.VerifyEffectAllowed();
    }

    /// <summary>
    /// Converts the host body's result: an admitted awaitable becomes the frame's pending
    /// operation, anything else goes through <see cref="JsValue.FromObjectWithType"/> with the
    /// declared return type.
    /// </summary>
    internal static JsValue CompleteHostCall(
        Engine engine,
        object? result,
        Type? returnType,
        HostAwaitableAdapter? adapter,
        HostContinuationFrame? hostFrame)
    {
        if (adapter is null)
        {
            return JsValue.FromObjectWithType(engine, result, returnType);
        }

        var pending = adapter.Observe(engine, result);
        var operation = hostFrame!.Run.BeginOperation(pending, adapter.ConvertResult);
        hostFrame.SetPendingOperation(operation);
        return JsValue.Undefined;
    }

    internal static HostAwaitableAdapter? ForReturnType(Type? returnType)
    {
        if (returnType is null || returnType.ContainsGenericParameters)
        {
            return null;
        }

        if (returnType != typeof(Task) && returnType != typeof(ValueTask))
        {
            if (!returnType.IsGenericType)
            {
                return null;
            }
            var definition = returnType.GetGenericTypeDefinition();
            if (definition != typeof(Task<>) && definition != typeof(ValueTask<>))
            {
                return null;
            }
        }

        if (_adapters.TryGetValue(returnType, out var adapter))
        {
            return adapter;
        }
        // Admission is complete before the private constructor's bounded reflection path.
        return _adapters.GetOrAdd(returnType, new HostAwaitableAdapter(returnType));
    }

    internal ValueTask<object?> Observe(Engine engine, object? awaitable)
    {
        if (awaitable is null)
        {
            Throw.TypeError(engine.Realm, "An implicit host-continuation method returned a null awaitable.");
        }

        // AsTask 只调用一次；其中也包含 IValueTaskSource 的单次消费。
        var task = _isValueTask
            ? _asTask is null
                ? ((ValueTask) awaitable).AsTask()
                : (Task) _asTask.Invoke(awaitable, parameters: null)!
            : (Task) awaitable;
        return AwaitResult(task, _resultProperty);
    }

    private static async ValueTask<object?> AwaitResult(Task task, PropertyInfo? resultProperty)
    {
        await task.ConfigureAwait(false);
        return resultProperty?.GetValue(task);
    }

    internal JsValue ConvertResult(Engine engine, object? result)
    {
        if (result is JsValue)
        {
            Throw.TypeError(engine.Realm,
                "An implicit host-continuation method must return CLR data, not JsValue. Use an explicit host-continuation result converter for JavaScript values.");
        }
        return _resultType is null
            ? JsValue.Undefined
            : JsValue.FromObjectWithType(engine, result, _resultType);
    }
}
