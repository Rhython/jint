# 支持面与限制矩阵

同 Engine 多函数 run 和破坏性变化见[共享脚本运行时](SHARED-RUNTIME.md)。函数 run 使用 `InvokeWithHostContinuationsAsync` 调用已保存的 Function。

## 1. 已测试支持

| 场景 | 状态 | 证据 |
|---|---|---|
| 普通 CLR 实例方法的四类 Task／ValueTask 返回值自动挂起 | 支持 | `HostContinuationClrMethodTests`、`HostAsyncMethodContinuationTests` |
| `CreateHostAwaitableFunction` 与同声明类型的 CLR 实例方法逐项等价（同步返回、四类 awaitable 挂起、同步／异步失败、`TypeError` 保留、不可挂起位置拒绝、scoped 调用） | 支持 | `HostAwaitableFunctionTests`、AOT smoke |
| 冷／热缓存、重载、泛型、继承、方法与参数恰好一次 | 支持 | `SupportsOverloadsGenericsAndInheritedMethods`、`PreservesArgumentCalleeAndBodySideEffectsAcrossRepeatedCalls` |
| awaitable converter 保守优先、DTO converter owner 线程与注册顺序 | 支持 | `AwaitableConverterKeepsOriginalPath`、`TypedResultConvertersRunInRegistrationOrderOnOwnerThread` |
| 自定义 ValueTask source 单次消费 | 支持 | `ValueTaskSourceIsConsumedExactlyOnce` |
| 顶层连续多个宿主异步调用 | 支持 | `ExecutesUnchangedSequentialWorkflowOnOwnerThread`、AOT smoke |
| 同步完成宿主 operation later-turn 恢复 | 支持 | `SynchronousHostCompletionStillResumesOnLaterTurn` |
| 多层普通函数嵌套 | 支持 | `ResumesNestedOrdinaryFunctionsAndMultipleEffectsInSameChild` |
| 同一 child frame 多次挂起 | 支持 | 同上 |
| 调用 callee getter/先前参数副作用不重放 | 支持 | `DoesNotReplayResolvedCalleeOrEarlierArguments` |
| 参数挂起后发现 callee 非函数 | 支持并保持 Engine 可用 | `NonCallableAfterSuspendedArgumentThrowsAndLeavesEngineUsable` |
| 参数恢复异常被 catch 后切换调用目标，局部资源立即归还 | 支持 | `CaughtArgumentFailureDoesNotReuseThePreviousCallTarget`、`CaughtArgumentFailureReleasesResourcesBeforeTheFrameCompletes` |
| `var/let/const` 多 declarator 按进度恢复，包括普通函数、module body 和 for 初始化 | 支持 | `MultipleDeclaratorsResumeWithoutReplayingOrRunningAhead`、`CaughtInitializerFailureClearsDeclarationProgress`、`MultiDeclaratorForHeadPreservesInitializedBindings` |
| 解构 RHS 挂起后再开始 pattern 处理、普通初始化结束后恢复 effect 权限 | 支持 | `SupportedInitializationRestoresEffectPermission` |
| `arguments` 对象跨挂起 | 支持 | `PreservesArgumentsObjectAcrossSuspension` |
| 循环内重复挂起 | 支持 | `SupportsRepeatedSuspensionInsideLoop` |
| `for-of`／`for-in` 循环体、右侧表达式与左侧成员目标的多次挂起：右侧不重新求值，迭代位置、每次迭代的绑定与闭包、`break`／`return`／异常时关闭迭代器与同步执行一致 | 支持 | `SuspendedEvaluationMatchesSynchronousEvaluation` |
| 循环测试表达式与对象字面量内多次挂起，已求值部分不重放 | 支持 | 同上 |
| 表达式右侧（参数、下标、分支）失败被 `catch` 后，同一表达式再次求值并在左侧挂起，不取回上一轮的操作数 | 支持 | 同上 |
| 标签模板的标签按直接调用挂起（宿主函数、awaitable、脚本函数作标签），标签与已求值插值不重放，模板对象身份不变 | 支持 | `HostTagSuspendsAndKeepsTemplateObjectIdentity`、`SuspendedInterpolationThenSuspendingTagResumeWithoutReplay`、`ScopedHostTagSuspendsLikeDirectCall` |
| 泛型入口 `requestSnapshot` 抛出的 `JavaScriptException` 原样到达脚本 | 支持 | `RequestSnapshotTypeErrorReachesScriptUnchanged` |
| `new` 的 constructor getter 和已求值参数不重放 | 支持 | `PreservesConstructorGetterAndArgumentsBeforeNew` |
| operation 异常注入原调用点 | 支持 | `InjectsHostFailureAtOriginalCallAndRunsFinallyOnce` |
| `catch/finally`，finally 恰好一次 | 支持 | 同上 |
| 外部挂起边界前排空可用微任务 | 支持 | `DrainsMicrotasksAtExternalSuspensionBoundary` |
| 强类型 request/result/final converter owner 线程 | 支持 | `GenericHostAndCompletionConvertersRunOnOwnerThread`、AOT smoke |
| Cancellation 清理和迟到完成忽略 | 支持 | `CancellationAbandonsPendingFrameAndReleasesEngine` |
| suspended Engine API 拒绝 | 支持 | `EngineApisAreRejectedWhileRunIsSuspended` |
| Dispose pending run | 支持 | `DisposeFaultsPendingRunAndIgnoresLateCompletion` |
| 加法链取消／Dispose 清空状态并归还 buffer，正常恢复不重放操作数 | 支持 | `AbortingSuspendedAdditionChainReleasesBufferExactlyOnce`、`NormalResumeReturnsAdditionChainBufferExactlyOnceWithoutReplayingOperands` |
| inline scheduler 拒绝 | 支持 | `RejectsInlineScheduler` |
| 错线程 scheduler 不执行 JS | 支持 | `WrongThreadSchedulerFaultsWithoutExecutingJavaScriptThere` |
| 默认 converter 拒绝后台携带 `JsValue` | 支持 | `DefaultResultConverterRejectsJsValueFromBackgroundContract` |
| 原生 Module 无挂起及 `Prepared<Module>` | 支持 | `ImportsPreparedModuleWithoutSuspension` |
| Module 同步/异步完成 host operation | 支持 | `ModuleSynchronousHostCompletionUsesLaterOwnerTurn`、`ModuleDependencyGraphSuspendsAndResumes` |
| 原生静态依赖图中的 module body 挂起 | 支持 | `ModuleDependencyGraphSuspendsAndResumes` |
| wrapper module 调用 imported default function 后挂起 | 支持 | `WrapperModuleCanInvokeImportedDefaultFunctionThatSuspends` |
| Module run overlap、取消与迟到完成 | 支持 | `ModuleRunRejectsOverlapAndCancellationIgnoresLateCompletion` |
| 严格模式随挂起 context 恢复 | 支持 | `StrictExecutionContextSurvivesHostSuspension` |
| 新 Advanced/snapshot/module 入口的暂停访问拒绝 | 支持 | `NewOwnerApisRejectSuspendedHostContinuation` |
| 恢复后 JS/host/约束失败不破坏 Engine 基础 context | 支持 | `FailureAfterSuspensionLeavesTheBaseContextIntact` |
| 原始 CLR/约束故障跨普通导入、continuation、新 parent 和循环成员缓存 | 支持 | `AbruptHostFailureIsSharedAcrossEntryPointsAndParents` |
| self-cycle、多节点循环、根/依赖/多个成员的重复挂起，body 副作用只一次 | 支持 | `CyclicBodiesExecuteOnceAcrossHostSuspensions` |
| 循环挂起后的失败对所有成员和新 parent 缓存 | 支持 | `SuspendedCyclicFailureIsCachedForEveryMember` |

## 2. 明确拒绝边界

以下路径在运行时主动报错，不会静默产生错误语义：

| 边界 | 原因 |
|---|---|
| direct `eval(...)` | 动态代码和 active lexical environment 的可恢复状态尚未审计 |
| indirect eval | 同上，且 realm/scope 语义不同 |
| 默认参数/解构参数初始化期间挂起，包括间接调用普通 helper | 普通函数 bindings 尚未完成，禁止在 snapshot／operation／CLR 方法体启动后才拒绝 |
| 解构过程内部的 computed key、default 或赋值目标求值中启动隐式 effect | pattern 尚未状态化，须在宿主启动前拒绝；不包括先完成 RHS 的挂起 |
| class constructor 函数体内挂起 | constructor 的 `this` 初始化、derived return/super 和实例元素语义尚未状态化 |
| `Array.prototype.map` 等同步 native callback 内挂起，包括直接 `map(host)` | native builtin 调用帧未保存，无法从 callback 返回点恢复 |
| `Function.prototype.call/apply`、`bind` 与 `Reflect.apply` 的 native 转调，包括直接转调显式 host 函数 | 该 native 转发边界尚未转换为可恢复状态机 |
| native stack 耗尽后的 StackGuard 迁移 | 会切到线程池，违反 owner-thread 不变量 |
| 普通 `Evaluate` 中直接调用 `HostContinuationFunction` | 没有 active run/frame 可保存 |
| 显式 JS async function/generator 中调用隐式 host function | 两套 suspendable 状态机会冲突，当前拒绝 |
| Module 依赖图中的 top-level `await` | async-module promise 状态机与隐式 frame 的恢复所有权尚未组合；执行 module body 前拒绝 |

显式宿主函数在这些 native 转调边界的拒绝发生于 handler／泛型 request snapshot／operation 之前，且可以被 JavaScript `catch` 捕获。`RejectsUnauditedNativeBoundaries` 与 `NativeBoundaryRejectionIsCatchableBeforeGenericHostSideEffects` 覆盖直接 `map(host)`、`call/apply/bind/Reflect.apply`，包括同步完成和未完成 operation 的配置；捕获拒绝后仍可发起受支持的直接调用。

参数初始化和解构内部的拒绝同样可捕获，且不会留下恢复投递；外层捕获后，同一个 run 中仍可发起合法 pending 操作。无隐式 effect 的默认值和 pattern 保持可用；拒绝不会回滚此前已发生的普通 JS 副作用。对应公共接口回归见 `HostContinuationRecoveryTests`。

## 3. 未验证，生产中应暂时禁止

以下场景没有专项证据，不应仅凭“可能工作”纳入生产支持：

- script getter/setter 函数体内部挂起；
- Proxy trap 内挂起；
- `valueOf`、`toString`、比较器、iterator protocol 等由 builtin 同步回调脚本的路径；
- `super()` 参数或 class field initializer 中挂起；
- optional call/chain 的所有复杂组合；
- tagged template tag 内嵌 native callback 后挂起；
- dynamic `import()` 与隐式 host effect 的组合；
- ShadowRealm；
- explicit resource management (`using`/`await using`) 与隐式 host effect 交叉；
- 极深递归、tail-call 相关路径；续体路径（含标签模板）进入脚本函数不做栈余量检查，开启 `StackOverflowGuard` 时极深递归会使进程栈溢出而非抛 RangeError；
- 多线程同时执行 Engine（多个 run 挂起并由 owner 串行恢复已支持）；
- continuation 状态序列化或跨进程恢复。

建议在脚本加载阶段进行 AST 规则检查，拒绝业务允许范围之外的宿主 effect 调用位置。

## 4. 与现代 ECMAScript 的关系

Jint 原有 parser/runtime 仍负责现代 ECMAScript 语法。新增机制没有把脚本降级为 ES5，也没有转换源码。但“Jint 支持某语法”不自动等于“该语法中的任意子表达式可隐式挂起”。支持判定以本矩阵和新增测试为准。

取消或 Dispose 终止的 module graph 不可复用；上表的取消支持仅指 owner-thread 清理与忽略迟到完成，不表示可以再次导入被终止的图。

## 5. 一次性语义

每个 `HostOperation`：

- 只接受第一个完成；
- 只允许消费一次；
- run 结束后不可恢复；
- 不提供 continuation object 给 JavaScript；
- 不支持多次 resume 同一捕获点。

依赖 Rhino multi-shot continuation 的脚本不能直接迁移到本实现。

维护这些契约的测试见 [主功能测试](../../../Jint.Tests/Runtime/HostContinuationTests.cs)、[公共恢复契约测试](../../../Jint.Tests.PublicInterface/HostContinuationRecoveryTests.cs)、[模块失败与循环恢复测试](../../../Jint.Tests/Runtime/HostContinuationModuleFailureTests.cs)、[调度器失败测试](../../../Jint.Tests/Runtime/HostContinuationSchedulerFailureTests.cs) 和 [资源清理测试](../../../Jint.Tests/Runtime/HostContinuationResourceCleanupTests.cs)。
