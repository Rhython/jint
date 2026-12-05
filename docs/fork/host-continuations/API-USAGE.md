# API 与使用指南

同 Engine 多函数 run 和破坏性变化见[共享脚本运行时](SHARED-RUNTIME.md)。函数 run 使用 `InvokeWithHostContinuationsAsync` 调用已保存的 Function。

示例省略常规 `using`、宿主服务实现及调用者提供的 `cancellationToken`。公开类型位于 `Jint`、`Jint.Native` 和 `Jint.Runtime.Continuations`；调度器示例还使用 `System.Collections.Concurrent` 与 `System.Threading`。

## 1. Owner 线程调度器

宿主必须实现：

```csharp
public interface IHostContinuationScheduler
{
    bool CheckAccess();
    void Post(Action callback);
}
```

契约：

- `CheckAccess()` 只有在 Engine 的固定 owner 事件循环线程上返回 `true`；
- `Post()` 可从任意线程调用；
- `Post()` 必须排入**后续** owner-thread turn；
- `Post()` 绝不能 inline 调用 callback；
- callback 必须在最初调用 `EvaluateWithHostContinuationsAsync` 的同一 managed thread id 上运行；
- 不允许把工作交给任意线程池线程后仅伪造 `CheckAccess=true`。

一个最小单线程调度器示例：

```csharp
public sealed class OwnerLoopScheduler : IHostContinuationScheduler, IDisposable
{
    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly AutoResetEvent _posted = new(false);
    private readonly int _ownerThreadId = Environment.CurrentManagedThreadId;

    public bool CheckAccess() =>
        Environment.CurrentManagedThreadId == _ownerThreadId;

    public void Post(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _queue.Enqueue(callback);
        _posted.Set();
    }

    public void PumpUntil(Func<bool> completed, CancellationToken cancellationToken)
    {
        if (!CheckAccess())
            throw new InvalidOperationException("Pump must run on the owner thread.");

        while (!completed())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_queue.TryDequeue(out var callback))
            {
                callback();
                continue;
            }
            _posted.WaitOne(TimeSpan.FromMilliseconds(50));
        }
    }

    public void Dispose() => _posted.Dispose();
}
```

实际产品应把 `Post` 接入已有单线程事件循环，而不是另建阻塞泵。上例只用于展示所有权规则。

## 2. 直接绑定 CLR 对象的异步实例方法

普通对象注册不需要逐方法创建 wrapper：

```csharp
engine.SetValue("api", service);

Task<string> completion = engine.EvaluateWithHostContinuationsAsync(
    """
    const first = api.LoadAsync("A");
    const second = api.LoadAsync("B");
    first + " / " + second;
    """,
    scheduler,
    completionConverter: static (_, value) => value.AsString());
```

其中 `service.LoadAsync(string)` 可声明返回 `Task<string>` 或 `ValueTask<string>`。成员名仍遵循上游 CLR interop 的解析规则，本扩展不自动去掉 `Async` 后缀。同一能力也适用于 `ImportModuleWithHostContinuationsAsync` 的模块调用链。

- 自动接管只在专用 continuation 模式中生效；普通 `Evaluate` 的 `TaskInterop`／Promise 转换保持不变，不需要为自动接管启用 `TaskInterop`。
- 识别的是重载／泛型解析后的声明返回类型：`Task<T>`、`Task`、`ValueTask<T>`、`ValueTask`。非泛型类型完成后返回 JS `undefined`；泛型结果在 owner 线程经现有 CLR→JS 转换器转换。完成结果内部的 Task 不会再次被隐式等待。
- 方法在 owner 线程开始，异步等待只接触 CLR 数据；已完成的任务也经过后续 turn，方法体和参数副作用不会在恢复时重放。ValueTask 只消费一次。
- 首版仅接管普通实例方法。静态／扩展方法、delegate、属性值、声明为 `object` 的返回值及自定义 awaitable 保持原转换行为。
- 在不支持的 getter、native callback、JS async／generator、`call`／`apply`／`bind` 转发，以及参数初始化和解构过程内部，已知需要自动挂起的方法在执行方法体之前被拒绝。
- `CancellationToken` 不会自动注入方法参数；现有 CLR 参数绑定规则不变。运行器取消只终止本次求值，底层操作的取消由服务自己协调。
- 自动接管时，返回 null Task 是契约错误；声明返回 JS 值的异步方法在启动前被拒绝，`Task<object>` 实际返回 `JsValue` 也被拒绝。有意返回现有 JS 值时使用显式 result converter。下述 converter 保守退回策略保留的是完整旧路径，不套用自动接管的契约检查。

**自定义 converter 优先：**若注册的 `IObjectConverter` 类型声明可能接管该 awaitable 的声明类型，则不启用自动接管，而是完整保留原转换路径。未声明处理类型的 converter 保守视为可能接管全部类型。仅处理 DTO 的 converter 应用 `AddObjectConverter(converter, typeof(MyDto))` 声明范围；它可在 owner 线程转换完成的 DTO，但不应声称处理整个 Task。转换器仍按原注册顺序工作。

这种便利入口使用普通反射式 CLR interop，不消除 NativeAOT 的成员保留要求，也不会让服务实例自动变成线程安全对象。精确控制转换、服务边界或 NativeAOT 时仍推荐下面的强类型入口。

## 2.0 宿主自行绑定参数的可等待函数

源生成器等自行转换参数的宿主，可以不经反射把成员暴露为与 CLR 实例方法等价的函数：

```csharp
var load = engine.Advanced.CreateHostAwaitableFunction<Task<string>>(
    "load",
    (thisObject, arguments) => ((Service) ((IObjectWrapper) thisObject).Target).LoadAsync(arguments[0].AsString()),
    length: 1);
```

`TResult` 就是被包装成员的声明返回类型，行为与 `SetValue` 暴露的、声明返回 `TResult` 的普通实例方法逐项一致：

- `invoke` 在调用处同步执行，接收 `this` 与参数数组，不得保留该数组。
- `TResult` 为 `Task`、`Task<T>`、`ValueTask`、`ValueTask<T>` 时，与反射路径共用同一套准入、scope、frame 与 effect 校验和 awaitable 适配器（已完成任务也经后续 turn、ValueTask 单次消费、异步失败注回原调用点、结果按 `T` 转换、拒绝 `JsValue` 结果）；不可挂起的位置在执行 `invoke` 之前拒绝；不在 continuation run 中时按 `JsValue.FromObjectWithType` 转换（`TaskInterop` 行为不变），例外是 scoped 同步入口：与反射路径一致，声明返回 awaitable 的调用在执行 `invoke` 前直接抛 `Error`，不做转换。
- 其他 `TResult` 同步返回，按 `JsValue.FromObjectWithType(engine, result, typeof(TResult))` 转换。
- `invoke` 同步抛出的 `JavaScriptException` 原样传播，保留 `TypeError` 等错误类型；其他异常与反射方法体抛出的相同，经 `Options.Interop.ExceptionHandler` 决定转为可捕获的 JS 错误或传播给宿主。两者都在调用处同步抛出，不挂起。

- 创建时与 `CreateHostContinuationFunction` 一样校验 owner 线程访问：引擎存在挂起的 run 时，不能在空闲 owner turn 上创建，须在没有挂起 run 时、或在 scoped 入口／执行片内创建。建议宿主在引擎初始化阶段预先创建。

与反射路径的差异：

- 参数由 `invoke` 自行转换，因此不可挂起位置的拒绝发生在参数转换之前。
- `invoke` 抛出的 `JavaScriptException` 完全不经过 `Options.Interop.ExceptionHandler`；反射路径会调用 handler（例如记日志），在 `CatchClrExceptions` 下还会改包成普通 `Error`。
- `invoke` 自行转换参数失败抛出的 `TypeError`，在 continuation run 中会记一次 `HostContinuationFailurePhase.Operation` 诊断，即使脚本 catch 住；反射路径的参数不匹配属于解析失败，不记诊断。

## 2.1 显式强类型 NativeAOT 友好宿主函数

```csharp
var askInput = engine.Advanced.CreateHostContinuationFunction<string, string>(
    "askInput",
    requestSnapshot: (_, args) => args[0].AsString(),
    operation: (prompt, cancellationToken) =>
        userService.AskInputAsync(prompt, cancellationToken),
    resultConverter: static (_, answer) => new JsString(answer),
    length: 1);
```

示例假定宿主服务返回 `ValueTask<T>`；如果服务返回 `Task<T>`，在 `operation` 中用 `new ValueTask<T>(serviceTask)` 包装，接口本身仍为 `ValueTask<T>`。

三个阶段的线程边界：

```text
requestSnapshot : owner thread，允许读取 JsValue/user thread-affine state
operation       : 可在任意线程完成，只能持有 CLR DTO
resultConverter : owner thread，允许构造 JsValue/读取 Engine realm
```

复杂结果应使用 DTO：

```csharp
internal sealed record ResourceDto(string Id, string Content);

var loadResource = engine.Advanced.CreateHostContinuationFunction<string, ResourceDto>(
    "loadResource",
    requestSnapshot: (_, args) => args[0].AsString(),
    operation: api.LoadResourceAsync,
    resultConverter: static (e, resource) =>
    {
        var obj = new JsObject(e);
        obj.Set("id", new JsString(resource.Id));
        obj.Set("content", new JsString(resource.Content));
        return obj;
    },
    length: 1);
```

显式宿主函数仅允许从已保存恢复位置的直接调用表达式或标签模板进入，普通同步脚本函数链内的直接调用也属于此范围。把函数直接传给 `[1].map(host)`，或经 `host.call`／`host.apply`／`host.bind`／`Reflect.apply` 等 native 转调，都会在 `requestSnapshot` 和 operation 启动前拒绝；非泛型入口同样在 handler 执行前拒绝。拒绝可由 JavaScript `catch` 捕获，不会把宿主结果注入外层 native 调用。详见 [支持矩阵](SUPPORTED-SURFACE.md)。

参数初始化（包括参数中的 computed key、default 及其调用的普通 helper）和解构过程内部也暂不允许隐式 effect。拒绝发生在宿主函数启动前，不留下同步完成 operation 的恢复投递，外层捕获后可继续合法调用。解构 RHS 中的直接调用仍可先挂起，得到真实结果后再处理 pattern；不含 effect 的默认值和解构保持原语义。此限制不回滚拒绝前已经执行的普通 JS 副作用。

## 3. 非泛型入口

```csharp
var function = engine.Advanced.CreateHostContinuationFunction(
    "operation",
    handler: (thisObject, arguments, cancellationToken) =>
    {
        // 只能在返回前读取 arguments/thisObject，并立即复制为 CLR 数据。
        var request = arguments[0].AsString();
        return new ValueTask<object?>(ServiceAsync(request, cancellationToken));
    },
    length: 1,
    resultConverter: static (_, result) => new JsString((string) result!));
```

`HostContinuationHandler` 接收到的参数数组会在 handler 返回后被清空。异步方法不得闭包捕获该数组、`JsValue`、Engine 或任何只能在 owner 线程访问的对象。

未提供 converter 时使用 `JsValue.FromObject`。这对简单 CLR primitive 方便，但生产 NativeAOT 项目应优先显式 converter，避免反射式包装扩大 AOT 和审计表面。

## 4. 暴露宿主对象

```csharp
engine.SetValue("askInput", askInput)
      .SetValue("loadResource", loadResource)
      .SetValue("send", send)
      .Execute("""
          globalThis.user = { askInput, send };
          globalThis.api = { loadResource };
      """);
```

请仅暴露显式 façade，不要在 NativeAOT 模式向不可信脚本开放任意 `AllowClr()` 或大范围 POCO 反射访问。

## 5. 执行脚本

推荐最终结果也在 owner 线程转为 CLR DTO：

```csharp
Task<string> completion = engine.EvaluateWithHostContinuationsAsync(
    script,
    scheduler,
    completionConverter: static (_, value) => value.AsString(),
    source: "workflow.js",
    cancellationToken);
```

可用 overload：

```csharp
Task<JsValue> EvaluateWithHostContinuationsAsync(
    string code,
    IHostContinuationScheduler scheduler,
    string? source = null,
    CancellationToken cancellationToken = default);

Task<TResult> EvaluateWithHostContinuationsAsync<TResult>(
    string code,
    IHostContinuationScheduler scheduler,
    Func<Engine, JsValue, TResult> completionConverter,
    string? source = null,
    CancellationToken cancellationToken = default);

// 同时提供 Prepared<Script> 版本。
```

返回 `Task<JsValue>` 时，结果仍受 Engine owner-thread 规则约束。跨线程消费时应使用泛型 overload，在 task 完成前已将结果变成纯 CLR DTO。

## 6. 事件循环集成

```csharp
var completion = engine.EvaluateWithHostContinuationsAsync(...);

// 调用立即执行到第一个 host effect 并返回；同步完成也经过后续 turn。
// 之后由现有事件循环自然消费 scheduler.Post 的 callback。
// 不要在 owner 线程对 completion 做 .Wait()/.Result。
```

当最后结果已被 `completionConverter` 转成 CLR DTO 后，外部代码可在其他线程观察完成 task；但 Engine 和 `JsValue` 仍不能跨线程访问。

## 6.1 执行原生 ECMAScript Module

通过 `Engine.Modules.Add` 注册的源码模块（包括 `Prepared<Module>`）可以在相同 owner 调度模型下导入：

```csharp
engine.Modules.Add("workflow", """
    export default function run(input) {
        return hostOperation(input);
    }
    """);
engine.Modules.Add("entry", """
    import run from "workflow";
    export const result = run("request");
    """);

Task<string> completion = engine.ImportModuleWithHostContinuationsAsync(
    "entry",
    scheduler,
    completionConverter: static (_, moduleNamespace) =>
        moduleNamespace.AsObject().Get("result").AsString(),
    cancellationToken);
```

公开 overload：

```csharp
Task<JsValue> ImportModuleWithHostContinuationsAsync(
    string specifier,
    IHostContinuationScheduler scheduler,
    CancellationToken cancellationToken = default);

Task<TResult> ImportModuleWithHostContinuationsAsync<TResult>(
    string specifier,
    IHostContinuationScheduler scheduler,
    Func<Engine, JsValue, TResult> completionConverter,
    CancellationToken cancellationToken = default);
```

传给 converter 的值是原生 module namespace object；import/export、live binding、依赖图链接和模块缓存继续使用 Jint 的 Module Record 实现，不做 CommonJS 改写。模块依赖图中的源码模块以及 entry module 直接或间接调用普通脚本函数时都可以挂起。

模块求值失败会被原生 module cache 保留；后续导入同一 entry、失败依赖或失败循环成员会再次传播该错误，而不会重新执行 module body。语句约束和直接 CLR fault 也采用这一终态策略。失败 run 清理完成后 Engine 可用于其他求值，但要重试失败模块必须创建新的 Engine/module graph。

此入口明确不支持依赖图中存在 top-level `await`；它会在执行任何模块 body 前抛出 `NotSupportedException`。dynamic `import()` 与隐式 host continuation 的组合也不在已支持边界内。未启用隐式 host effect 的普通模块求值仍走上游路径；对本扩展已失败模块的普通导入也会传播缓存失败。

## 7. 取消与 Dispose

```csharp
using var cts = new CancellationTokenSource();
var completion = engine.EvaluateWithHostContinuationsAsync(
    script, scheduler, converter, cancellationToken: cts.Token);

cts.Cancel(); // 触发 owner-thread 清理 turn
```

- operation 应尊重传入 token；
- 即使 operation 不响应取消，run 也会放弃 frame，迟到结果被忽略；
- `engine.Dispose()` 必须在 owner 线程调用；
- Dispose pending run 会使 completion 以 `ObjectDisposedException` 失败；
- 不能在正在执行的 slice 内 Dispose。
- 取消或 Dispose 终止的 module graph 不可复用；不得用普通或 continuation 导入入口重试。应创建新的 Engine/module graph，见 [生命周期边界](THREADING-AND-LIFECYCLE.md)。

## 8. 错误示例

禁止保留 JS 参数：

```csharp
// 错误：后台 continuation 捕获 arguments[0]。
handler: (_, arguments, _) =>
    new ValueTask<object?>(Task.Run(() => arguments[0].ToString()));
```

正确做法：

```csharp
handler: (_, arguments, _) =>
{
    var text = arguments[0].AsString(); // owner thread snapshot
    return new ValueTask<object?>(Task.Run<object?>(() => Process(text)));
}
```

禁止 inline scheduler：

```csharp
public void Post(Action callback) => callback(); // 会被运行时检测并拒绝
```

禁止 owner 线程阻塞等待：

```csharp
completion.GetAwaiter().GetResult(); // 在事件循环仍需继续 pump 时会死锁
```
