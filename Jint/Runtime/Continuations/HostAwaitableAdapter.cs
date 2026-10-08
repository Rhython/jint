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
