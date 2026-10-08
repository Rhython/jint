# Mono.Jint 共享脚本多运行

每个 Engine 可以在同一 owner 线程串行执行多个可挂起的普通脚本函数。存活 run 集合与当前执行 run 分离；每次调用持有独立逻辑帧、参数数组快照和完成状态，函数、对象和闭包仍按身份共享。

```csharp
var entry = engine.Modules.Import("content").Get("run");
Task<string> result = engine.InvokeWithHostContinuationsAsync(
    entry, JsValue.Undefined, [context], scheduler,
    static (_, value) => value.AsString(), cancellationToken);
```

## 线程和可用 API

Engine 在首次 continuation 启动时绑定 owner；所有后续入口校验 managed thread id。scheduler 的 `Post` 必须排队到后续 turn，不允许 inline 恢复。不同 scheduler 可以共用同一 owner，不能迁移 Engine。

owner 空闲且存在挂起 run 时，可以构造普通数据值并启动新的函数 run。普通 Evaluate/Invoke、GetValue/SetValue、模块操作及受门禁的 Advanced API 被拒绝。当前执行片段内禁止同步重入、启动其他 run 和 Dispose。

函数入口接受本 Engine 的普通脚本函数，拒绝 async、generator、bound/native 函数及 class constructor，并拒绝调试模式、非空微任务队列和执行期间的 Promise/async/generator 混用。函数 run 与顶层 Evaluate run 不能重叠。模块初始化只能在没有其他 run 时进行，初始化 run 存活时不能启动其他 run。

## 身份、故障和清理

`HostContinuationGeneration` 表示 Engine 世代。`CurrentHostContinuationIdentity` 是当前 owner 片段的不透明 run 身份。`LastHostContinuationDiagnostic` 记录最近故障的 run、阶段、原异常及是否禁用 Engine。

业务异常、转换失败、约束与取消只结束目标 run。调度通道或内部完整性故障会禁用 Engine，并使全部存活 task 有可见失败；真实 owner 负责 Dispose。取消和 Dispose 不执行被中止脚本的 finally，也不撤回 CLR 业务结果。迟到完成不能恢复已经终止的 run。

每片段重新建立逻辑调用栈，语句、时间和分配预算按片段重置。共享解释器缓存会在片段结束时清理，避免保留调用参数及临时环境。

## 包身份

打包身份为 `Mono.Jint`，预发布版本后缀包含源码提交及源文件摘要；程序集和命名空间仍为 `Jint`。与上游包不能同时引用。
