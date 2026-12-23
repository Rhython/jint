# Jint fork 使用说明

## 上游基点与差异

本 fork 基于上游 [`v4.18.2`](https://github.com/sebastienros/jint/releases/tag/v4.18.2)，基点提交为 `3670c1bdad156f150bee7f1b397c6e02a1927e70`。仓库根 [README](../../README.md) 的正文保留上游说明；此目录集中说明 fork 的差异，不把 fork 功能宣称为上游 API。

打包身份为 `Mono.Jint`，预发布版本带 `mono-shared-runtime` 后缀；程序集及命名空间保持 `Jint`，不能与普通上游包同时引用。源码提交与验证记录见[共享运行时交付说明](host-continuations/SHARED-RUNTIME.md)。

主要差异：

- 新增实验性 [隐式宿主 continuation](host-continuations/README.md)：同步表面的 JavaScript 调用可在等待异步 C# 宿主操作时让出线程，再在同一个 owner 线程继续。
- 调整运行时与测试目标框架；没有更改 Acornima → Interpreter → Runtime → Interop 的基本分层。
- 保留模块恢复、失败缓存、调度器故障与资源清理的回归测试，及 NativeAOT smoke 项目。

## 动态 Scope 与共享执行

一个 Engine 的 owner 线程串行执行片段，同一个函数实例可供多个 run 同时挂起并交错恢复。每个 run 可带自己的 `JsScope`：顶层属性写入 child，parent 保持不变；`SealObject` 拒绝直接修改共享对象。真实词法捕获和未 seal 的嵌套对象仍按引用共享，写入由调用方协调。

这套保护面向可信宿主防误用。Scope、parent 和对象都必须属于同一 Engine，不支持跨线程同时执行 JS，也不支持活对象跨 Engine 使用。用法与限制见 [动态 Scope 说明](scopes/README.md)。

## 目标框架

| 项目 | 当前目标 |
|---|---|
| Jint 运行时 | `netstandard2.1;net8.0;net10.0` |
| 主测试、PublicInterface、CommonScripts | `net10.0` |
| HostContinuations NativeAOT smoke | `net10.0` |
| 源码生成器 | 上游的 `netstandard2.0` 普通构建方案 |

实际配置分别见 [Jint 项目](../../Jint/Jint.csproj)、[主测试项目](../../Jint.Tests/Jint.Tests.csproj)、[PublicInterface 项目](../../Jint.Tests.PublicInterface/Jint.Tests.PublicInterface.csproj)、[CommonScripts 项目](../../Jint.Tests.CommonScripts/Jint.Tests.CommonScripts.csproj)、[smoke 项目](../../Jint.HostContinuations.AotSmoke/Jint.HostContinuations.AotSmoke.csproj) 和 [源码生成器项目](../../Jint.SourceGenerators/Jint.SourceGenerators.csproj)。源码生成器的编译工具目标不表示此 fork 发布 `netstandard2.0` 运行时资产。

上游 README 中的 .NET Framework／旧 .NET Standard 支持说明适用于上游，不适用于此 fork 的运行时目标。SDK 选择遵循仓库 [global.json](../../global.json)；构建使用当前集中管理的依赖配置。

## 正常构建与验证

从仓库根目录运行：

```bash
dotnet build -c Release
dotnet test Jint.Tests/Jint.Tests.csproj -c Release --filter "FullyQualifiedName~HostContinuation" --blame-hang-timeout 30s
dotnet test Jint.Tests.PublicInterface/Jint.Tests.PublicInterface.csproj -c Release --blame-hang-timeout 30s
```

专项过滤包含 HostContinuation 系列测试类，包括普通 CLR 异步方法回归，而不只包含 `HostContinuationTests`。完整主测试、Test262 和其他测试项目仍按仓库 [AGENTS.md](../../AGENTS.md) 的命令执行。宿主契约检查可作为独立测试配置运行：

```powershell
$env:JINT_HOST_CONTRACT_VERIFICATION = '1'
dotnet test Jint.Tests/Jint.Tests.csproj -c Release --filter "FullyQualifiedName~HostContinuation" --blame-hang-timeout 30s
dotnet test Jint.Tests.PublicInterface/Jint.Tests.PublicInterface.csproj -c Release --blame-hang-timeout 30s
```

这里给出的是可重复运行的入口，不是一次性通过证明。能力依据是当前设计、明确限制和回归测试；构建／测试输出、机器配置与原生二进制应在使用时重新核验。

## 当前能力与限制

- 支持普通同步函数调用链、明确测试过的表达式／循环／异常路径，以及无 top-level await 的原生静态模块依赖图。
- 同步完成的宿主操作也必须通过后续 owner-thread turn 恢复；Engine 与 `JsValue` 不跨线程迁移。
- continuation 是一次性宿主 effect，不是可克隆、多次恢复或可序列化的 first-class continuation。
- 模块求值失败缓存后不能重执行该图；取消或 Dispose 终止的 module graph 同样不在可复用范围内，应创建新的 Engine/module graph。
- top-level await 模块图、动态 import 组合及未状态化的 native callback 边界不能据上游语法支持推断为可隐式挂起。
- NativeAOT smoke 不等于任意 CLR interop 可安全裁剪；每个业务 façade 和目标 RID 需要独立验证。

详细说明见 [功能入口](host-continuations/README.md)、[API 指南](host-continuations/API-USAGE.md)、[支持矩阵](host-continuations/SUPPORTED-SURFACE.md)、[生命周期](host-continuations/THREADING-AND-LIFECYCLE.md)、[安全边界](host-continuations/SECURITY-AND-RISKS.md) 和 [NativeAOT 使用建议](host-continuations/NATIVEAOT.md)。

## 使用方反馈

- 显式 native 转调准入及加法链取消／Dispose 的 buffer 清理已修复；对应回归见 `HostContinuationTests`、`HostContinuationResourceCleanupTests`，调用政策见 [支持矩阵](host-continuations/SUPPORTED-SURFACE.md)。
