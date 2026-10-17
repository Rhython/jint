# 隐式宿主 continuation

同 Engine 多函数 run 和破坏性变化见[共享脚本运行时](SHARED-RUNTIME.md)。函数 run 使用 `InvokeWithHostContinuationsAsync` 调用已保存的 Function。

本目录说明 Jint fork 的实验性宿主 continuation 扩展。上游基点、运行时／测试目标框架和普通构建入口见 [fork 总览](../README.md)。

## 执行模型

脚本仍可使用同步表面语法：

```javascript
let answer = user.askInput("which one you want to load");
let resource = api.loadResource(answer);
let data = user.send(resource.content);
data;
```

通过 `SetValue` 绑定普通 CLR 对象的异步实例方法，或注册显式宿主函数，再用 `EvaluateWithHostContinuationsAsync` 执行时，解释器保存逻辑调用状态并返回控制权。宿主操作完成后，调度器把恢复 callback 排入后续 turn，回到**启动 run 的同一个 owner 线程**，将 CLR 结果转换为 `JsValue` 并继续执行。同步完成的 `ValueTask` 也走后续 turn；产品事件循环不能 inline 恢复或阻塞等待 completion。

普通嵌套函数、明确测试过的参数／赋值／循环／异常路径复用 Jint 的 suspend-data。静态 ECMAScript Module 图可用 `ImportModuleWithHostContinuationsAsync`，继续使用原生 import/export、live binding 和模块记录；不转写为 CommonJS。

这是单次恢复的宿主 effect 模式，不提供可复制、多次恢复、序列化或跨线程迁移的 continuation 对象。支持某种 ECMAScript 语法，不等于该语法中的任意位置可隐式挂起。

## 文档索引

- [设计](DESIGN.md)：逻辑 frame、恢复状态、模块上下文与失败缓存。
- [API 与示例](API-USAGE.md)：调度器、强类型 request/result 和脚本／模块入口。
- [线程与生命周期](THREADING-AND-LIFECYCLE.md)：所有权、取消、Dispose、迟到完成和不可复用的终止模块图。
- [支持面](SUPPORTED-SURFACE.md)：支持、主动拒绝、未验证的边界及测试入口。
- [安全与风险](SECURITY-AND-RISKS.md)：宿主数据、资源配额、故障隔离与升级风险。
- [NativeAOT](NATIVEAOT.md)：正常发布方式、保留策略、警告与业务验证要求。

## 维护契约

当前可运行的测试与示例：

- [HostContinuationTests](../../../Jint.Tests/Runtime/HostContinuationTests.cs)：主流程、线程、严格模式、公开入口与模块调用。
- [普通 CLR 方法回归](../../../Jint.Tests/Runtime/HostContinuationClrMethodTests.cs) 与 [公开对象绑定测试](../../../Jint.Tests.PublicInterface/HostAsyncMethodContinuationTests.cs)：自动 awaitable、converter 策略与调用资格隔离。
- [HostAwaitableFunctionTests](../../../Jint.Tests.PublicInterface/HostAwaitableFunctionTests.cs)：宿主绑定参数的可等待函数与反射 CLR 方法的逐项对照。
- [HostContinuationModuleFailureTests](../../../Jint.Tests/Runtime/HostContinuationModuleFailureTests.cs)：恢复失败、跨入口缓存、self-cycle、多节点 SCC 和 body 恰好一次。
- [HostContinuationSchedulerFailureTests](../../../Jint.Tests/Runtime/HostContinuationSchedulerFailureTests.cs)：调度器故障与隔离。
- [HostContinuationResourceCleanupTests](../../../Jint.Tests/Runtime/HostContinuationResourceCleanupTests.cs)：缓冲区、reference、frame 与可达对象释放。
- [NativeAOT smoke](../../../Jint.HostContinuations.AotSmoke/Program.cs)：显式 DTO、owner-thread 转换和原生可执行程序入口。

从仓库根目录运行专项测试：

```bash
dotnet test Jint.Tests/Jint.Tests.csproj -c Release --filter "FullyQualifiedName~HostContinuation" --blame-hang-timeout 30s
```

文档不嵌入一次性测试统计或把旧审计结果作为当前保证。启用前应按业务脚本和宿主调用边界阅读支持矩阵并执行测试；top-level await 图被拒绝，取消或 Dispose 后不得复用对应 module graph。
