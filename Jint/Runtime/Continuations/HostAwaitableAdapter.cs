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

    private HostAwaitableAdapter(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.PublicProperties)] Type returnType)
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
                    Throw.NotSupportedException($"The AsTask member for {returnType} is unavailable. Preserve the awaitable members when publishing NativeAOT.");
                }
                _resultProperty = _asTask.ReturnType.GetProperty(nameof(Task<object>.Result));
            }
            else
            {
                _resultProperty = returnType.GetProperty(nameof(Task<object>.Result));
            }
            if (_resultProperty is null)
            {
                Throw.NotSupportedException($"The Result member for {returnType} is unavailable. Preserve the awaitable members when publishing NativeAOT.");
            }
        }
    }

    internal bool ReturnsJavaScriptValue =>
        _resultType is not null && typeof(JsValue).IsAssignableFrom(_resultType);

    internal static HostAwaitableAdapter? ForReturnType(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.PublicProperties)] Type? returnType)
    {
        if (returnType is null)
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
        // 显式传递带成员保留契约的 Type，不让字典 factory 丢失 trimming 注解。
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
