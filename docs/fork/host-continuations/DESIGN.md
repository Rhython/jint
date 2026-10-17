# 设计方案

## 1. 问题定义

目标脚本将异步宿主操作写成普通调用：

```javascript
const value = host.operation(input);
use(value);
```

约束如下：

- `host.operation` 实际返回异步结果；
- 等待期间不能阻塞任何线程；
- Jint 和宿主线程敏感数据只能在一个固定事件循环线程访问；
- 原始脚本不能依赖作者正确添加 `await`；
- 需要保留现代 JavaScript 解析和执行能力；
- 运行时需要可由 .NET NativeAOT 发布。

普通 C# 异常无法满足要求：它会展开 CLR 调用栈，并触发普通函数环境清理。普通 Promise 也无法满足要求：未写 `await` 的脚本会得到 Promise 对象而非结果。因此必须让解释器的逻辑执行状态存在于堆对象中，并能在后续事件循环 turn 重新进入。

## 2. 设计原则

### 2.1 复用 Jint 已有 suspend-data

当前 Jint 已为 generator 和 async function 保存：

- statement-list 位置；
- 二元/条件表达式已求值的左操作数；
- 调用/数组参数缓冲区；
- 赋值左值及原值；
- member expression 的 base/this；
- 循环迭代器、block/catch 环境；
- object/template/tagged-template 的部分构造状态；
- `try/finally` 的 pending completion。

本实现新增 `HostContinuationFrame : ISuspendable`，使普通同步函数调用也能复用这些状态保存点。

### 2.2 每次普通函数调用一个逻辑 frame

AST 节点会被多个调用共享，递归和并发逻辑调用不能共享恢复字典。因此每次普通 `ScriptFunction` 调用创建独立 `HostContinuationFrame`，形成：

```text
Root script frame
  └─ ordinary function frame A
       └─ ordinary function frame B
            └─ pending HostOperation
```

每个 frame 独立拥有：

- `SuspendDataDictionary`；
- 保存的 `ExecutionContext`；
- 是否已完成参数/绑定初始化；
- `arguments` 对象生命周期；
- 当前挂起 operation 或 child frame；
- 恢复点节点身份；
- 每个 `try` 在 suspend-data 中保存的 `finally` pending completion。

### 2.3 异步边界只传 CLR 数据

调用宿主函数时：

1. 在 owner 线程执行 `requestSnapshot`，把 `JsValue` 输入转为不可变 CLR DTO；
2. 清空临时 `JsValue[]` 快照，禁止异步 operation 保留 JavaScript 对象；
3. `operation(TRequest, CancellationToken)` 可在任意线程完成，只返回 CLR `TResult` 或异常；
4. 完成线程调用 scheduler 的 `Post`，不得访问 Engine；
5. owner 线程执行 `resultConverter`，把 CLR 结果构造为 `JsValue`；
6. 结果注回原 `CallExpression`。

这是 NativeAOT 和线程安全的推荐接口：

```csharp
CreateHostContinuationFunction<TRequest, TResult>(
    string name,
    Func<JsValue, JsValue[], TRequest> requestSnapshot,
    Func<TRequest, CancellationToken, ValueTask<TResult>> operation,
    Func<Engine, TResult, JsValue> resultConverter,
    int length = 0)
```

### 2.4 普通 CLR 异步实例方法

`SetValue` 和上游对象包装／重载绑定保持原接口。在可恢复的直接调用处，`JintCallExpression` 仅对实际 callee 为 `MethodInfoFunction` 的方法显式传递当前 frame。该资格是调用参数，不存入 Engine、callee 实例或线程环境，因此参数转换、getter、native callback 和同一 callee 的重入不能继承外层调用资格。

方法解析并绑定完成后，在调用方法体前检查声明的 awaitable 类型和资格。可能接管 awaitable 本体的自定义 converter 优先，保守退回原转换路径。自动模式取得方法的一次执行结果后，把 CLR awaitable 交给原 `HostOperation`，不是再次调用 handler。适配器只缓存声明类型的反射元数据；后台等待 CLR 结果，owner 线程以声明的结果类型执行现有转换器。

`Engine.Advanced.CreateHostAwaitableFunction<TResult>` 创建的内部 `HostAwaitableFunction` 把宿主委托当作声明返回 `TResult` 的实例方法：调用前的准入判断与调用后的结果处理由 `HostAwaitableAdapter.ForHostCall`／`CompleteHostCall` 提供，`MethodInfoFunction` 使用同一对方法，`JintCallExpression` 同样只对直接调用传入当前 frame。

continuation 专用调用逻辑与普通脚本 frame 实现分别放在 `JintCallExpression.HostContinuations.cs`、`ScriptFunction.HostContinuations.cs`；interop 接口在 `MethodInfoFunction.HostContinuations.cs`。上游热点文件只保留入口和少量钩子，普通 fast/register/leaf/tail-call 及模块图算法不因文件隔离而改写。文件隔离可降低补丁维护面，但不消除未来上游对同一协议的语义冲突。

## 3. 执行状态机

### 3.1 Run 状态

每个 `HostContinuationRun` 独立拥有逻辑帧；Engine 的存活集合可以包含多个 run，当前执行字段仅在片段及清理期间有值：

```text
Created
  │ initial synchronous slice
  ├───────────────► Completed / Faulted / Canceled
  │
  ▼
Suspended ── Post(later owner turn) ──► Resuming
   ▲                                      │
   └──────────── another host effect ─────┘
```

关键字段：

- `OwnerThreadId`：开始执行时捕获，不允许迁移；
- `_sliceRunning`：防止执行片段重入；
- `_ownerAccessDepth`：仅执行/清理片段临时开放 Engine API；
- `_resumeScheduled`：合并重复完成/取消唤醒；
- `_postInProgress`/`_postThreadId`：检测 scheduler inline 执行；
- `_completed`/`_cleaned`：一次性完成和幂等清理；
- `_deferredOwnerFailure`：当前 slice 内产生的 owner-side 调度错误延迟到安全退出点处理。

### 3.2 Frame 状态

```text
Running ── host call/child suspension ──► Suspended
   ▲                                          │
   └──────── PrepareResume + re-entry ────────┘
   │
   └──────────────────────────────► Completed
```

挂起时保存当前 `ExecutionContext`。恢复时重新压入该 context，并从 statement-list 与 expression suspend-data 记录的节点位置执行。

### 3.3 CallExpression 状态

`HostCallSuspendData` 分四阶段：

- `None`：未挂起；
- `Arguments`：callee、reference、`this` 已解析，参数列表求值期间挂起；
- `Operation`：直接宿主 operation 挂起；
- `Child`：普通脚本函数子 frame 挂起。

保存内容包括：

- callee reference；
- reference record；
- callable；
- `this`；
- operation 或 child frame。

因此恢复时不会重复执行：

- getter/proxy 形式的 callee 解析；
- 已执行的参数副作用；
- 宿主 operation；
- 已进入的普通函数前半段。

### 3.4 NewExpression 状态

当构造参数中发生挂起，`HostNewSuspendData` 保存已经解析的 constructor，恢复后不会重复执行 constructor getter。构造函数**体内**发生宿主挂起目前是硬拒绝边界，原因见限制文档。

## 4. 执行序列

```text
Owner thread             Jint                       I/O completion thread
    │                      │                                  │
    │ Evaluate...          │                                  │
    ├─────────────────────►│ execute script                   │
    │                      │ requestSnapshot(JsValue→DTO)     │
    │                      │ start ValueTask                  │
    │                      │ save frame/context               │
    │◄─────────────────────┤ return incomplete Task           │
    │ event loop free      │                                  │
    │                      │                      I/O completes│
    │                      │◄─────────────────────────────────┤
    │                      │ scheduler.Post(callback)         │
    │◄────────────────────────────────────────────────────────┤
    │ later event turn     │                                  │
    ├─────────────────────►│ verify same owner thread         │
    │                      │ resultConverter(DTO→JsValue)     │
    │                      │ inject at original call          │
    │                      │ continue script                  │
```

## 5. 异常语义

- operation fault：在 owner 线程调用 `Throw.FromClrException`，表现为原宿主调用抛出的 JavaScript 异常；
- result converter fault：完成 Task fault，并清理逻辑 frames；
- JavaScript `catch`：可捕获 operation 异常；
- JavaScript `finally`：由 Jint suspendable pending-completion 机制保证在真实离开作用域时执行，而不是在外部等待期间提前执行；
- scheduler 错线程/inline：不在错误线程继续执行 JavaScript，完成 Task fault；
- cancellation：下一次 owner-thread 唤醒进入取消清理；
- Dispose：owner 线程终止 pending run，迟到完成被忽略。

## 6. 微任务边界

当脚本因外部宿主 operation 返回控制权时，当前 JavaScript job 已结束。本实现先在 owner 线程调用 `RunAvailableContinuations()` 排空当前可用 Jint microtasks，再等待外部事件循环恢复。专项测试验证 Promise microtask 在外部恢复前按该边界执行。

这不是浏览器或 Node 的完整事件循环模拟；宿主仍需定义自身宏任务/事件 turn 规则，并确保 `Post` 总是排队而非 inline。

## 6.1 Module 执行

`ImportModuleWithHostContinuationsAsync` 仍通过 Jint 原生 Module Record 完成解析、链接、依赖遍历、import binding 和 namespace 创建。无 top-level await 的 `SourceTextModule` body 使用 root `HostContinuationFrame` 作为 suspendable；挂起后活动 DFS 记录暂时回到 `Linked`。SCC 中已执行 body、但尚待循环根完成的成员保留 body-completed 进度，不会在恢复遍历中重放。已提交的依赖保持 `Evaluated`。

每个 `SourceTextModule` 独占其模块 `ExecutionContext` 的进入、保存、恢复和退出责任。只有实际挂起的模块取回保存的 context；正常返回、JavaScript throw completion 和直接 CLR/约束异常都退出该次进入的 context，不由 Engine 再次弹出。严格模式随 context 保存，后续 owner turn 从同一模块 statement-list 位置继续，不经过同步 `DrainEventLoopUntilSettled`。

模块 body 正常结束后执行环境资源清理，并按 SCC 求值顺序提交 `Evaluated` 状态。取消、Dispose 或迟到 operation completion 仍由同一个 run/frame 清理路径处理。top-level await 使用另一套 async-module promise 状态机，当前入口在执行前拒绝包含它的整个依赖图，避免两套 suspension 所有权交叉。

模块 body 或活动依赖图失败时，求值错误会提交到当时活动的模块记录；以后通过 continuation 入口或普通 `Modules.Import` 导入 entry、失败依赖、失败循环成员或引用它们的新 parent，都传播缓存的失败，不会返回成功 namespace 或重新执行 body。语句约束或 CLR fault 等非 JavaScript completion 同样作为该图的终态故障缓存。body 已进入的模块 `ExecutionContext` 在这些直接异常路径上仍会退出，因此 run 清理后 Engine 可继续执行不依赖该失败图的代码，但失败图本身不可重试。

取消或 Dispose 终止的 module graph 不在可复用范围内。清理后即使 Engine 能执行其他普通非模块代码，也不得再次导入该图；重试应创建新的 Engine/module graph。

## 7. Engine 所有权

一个 Engine 有存活 run 集合和唯一当前执行 run。owner 空闲 turn 可以创建普通参数对象并启动另一个函数 run，片段内禁止重入；普通外部 Engine API 仍受门禁。后台完成线程只投递，不能访问 JS。调度通道或完整性故障禁用 Engine，由真实 owner Dispose 全部 run。

这是对旧单 run 合同的统一替换，没有兼容模式。函数调用、Evaluate 与模块初始化的支持面、共享缓存清理见[共享运行时交付说明](SHARED-RUNTIME.md)。

## 8. 与 Rhino continuation 的差异

| 能力 | 本实现 | Rhino continuation |
|---|---|---|
| 普通同步表面语法调用异步宿主 | 支持 | 支持 |
| 单次挂起后恢复 | 支持 | 支持 |
| continuation 作为 JS first-class 对象 | 不支持 | 支持相关 API |
| 同一 continuation 多次恢复 | 不支持 | 可支持 multi-shot 场景 |
| continuation 克隆/序列化 | 不支持 | 取决于 Rhino 使用方式 |
| 跨任意 native frame | 明确限制 | Rhino 本身也有限制 |
| 固定 C# owner 线程 | 强制 | 由 Java 宿主策略决定 |

因此扩展名称使用“隐式宿主 continuation”，避免误导为 Rhino API 的逐项移植。
