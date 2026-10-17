# NativeAOT 使用建议

## 推荐的宿主边界

使用 `CreateHostContinuationFunction<TRequest, TResult>`，让 request/result 为显式 CLR DTO：

1. owner 线程读取 JavaScript 参数并立即复制为 DTO。
2. 异步 operation 只保留 DTO、token 和线程安全服务；不能保留 Engine、`JsValue` 或参数数组。
3. owner 线程显式把结果构造为 `JsValue`。
4. 用泛型 completion converter 在 owner 线程把最终值转换为纯 CLR 数据，再让其他线程观察完成 task。

具体 API 与示例见 [API 指南](API-USAGE.md)。不要为便利向不可信脚本开放任意 `AllowClr()`、反射式 POCO 转换或动态类型发现；JSON 等反射敏感操作应使用业务自身的 source-generated 元数据。

## 普通 CLR 对象方法的自动挂起

`SetValue("api", service)` 可以直接暴露 Task／ValueTask 实例方法，但仍属于反射式 CLR interop。业务需要保留服务方法／重载和 DTO 成员。implicit continuation 适配器自身通过 `DynamicDependency` 保留 `Task<T>.Result` 和 `ValueTask<T>.AsTask`；调用方无需为每个 awaitable 返回类型另写保留声明。适配器仅准入精确的 `Task`、`ValueTask` 及已闭合的 `Task<T>`、`ValueTask<T>`，按声明类型读取固定成员，不依赖编译器生成的异步状态机类型，也不动态生成泛型适配器。

[smoke 程序](../../../Jint.HostContinuations.AotSmoke/Program.cs) 仅对暴露的服务方法使用 `DynamicDependency`，对字符串及整数 Task／ValueTask 的 scoped continuation 实际提取结果，不手工保留 awaitable 成员。业务仍应为服务、DTO 和反射绑定制定保留策略；任意动态泛型方法及未知 awaitable 类型不在该适配器的准入合同中。

`CreateHostAwaitableFunction<TResult>` 由宿主自行绑定参数，不反射解析服务方法；awaitable 结果仍由同一适配器按 `TResult` 提取。

自动绑定不会替代显式 request/result converter 的 NativeAOT 优势，也不会静默处理 `Task<JsValue>`。普通对象方法和显式强类型函数应分别建立真实原生 smoke。

## 正常构建、发布和执行

[smoke 项目](../../../Jint.HostContinuations.AotSmoke/Jint.HostContinuations.AotSmoke.csproj) 目标为 `net10.0`。先准备仓库 SDK／依赖和目标平台需要的原生工具链：Windows 需要可用的 Visual Studio C++／Windows SDK 工具，Linux/macOS 需要对应链接器与开发库。

从仓库根目录运行托管程序可检查主流程：

```bash
dotnet run --project Jint.HostContinuations.AotSmoke/Jint.HostContinuations.AotSmoke.csproj -c Release
```

托管运行不能替代 NativeAOT 验证。为实际目标 RID 发布并执行生成的程序，例如 Windows x64：

```powershell
dotnet publish Jint.HostContinuations.AotSmoke/Jint.HostContinuations.AotSmoke.csproj -c Release -r win-x64
& ./artifacts/publish/Jint.HostContinuations.AotSmoke/release_win-x64/Jint.HostContinuations.AotSmoke.exe
```

Linux x64 示例：

```bash
dotnet publish Jint.HostContinuations.AotSmoke/Jint.HostContinuations.AotSmoke.csproj -c Release -r linux-x64
./artifacts/publish/Jint.HostContinuations.AotSmoke/release_linux-x64/Jint.HostContinuations.AotSmoke
```

路径遵循仓库默认 artifacts 输出配置；若自行覆盖输出路径，应执行实际 publish 目录中的程序。程序预期打印 `HOST_CONTINUATION_AOT_OK:sent:payload` 和 `HOST_CONTINUATION_CLR_METHOD_AOT_OK:task:value-task:undefined:undefined`；共享函数 smoke 还输出 `SHARED_SCRIPT_RUNTIME_AOT_OK:a:17:b:27`，宿主绑定参数的可等待函数输出 `HOST_AWAITABLE_FUNCTION_AOT_OK:43:value`。必须同时检查 publish、运行退出码及真实输出，不能仅凭存在二进制判断成功。每个目标 RID 都需独立发布和运行，这些命令不声明任何平台已经验证。

## Smoke 的保留和警告边界

项目显式包含：

```xml
<TrimmerRootAssembly Include="Jint" />
```

并保留 AOT／trim 诊断，不把 smoke 中的诊断一律提升为构建错误。这种配置用于分离“特定调用流程能否生成并运行原生代码”和“全部 Jint CLR interop 是否能安全裁剪”两个问题：

- rooting 整个 Jint 不是最小原生镜像的保证。
- smoke 成功不表示所有反射互操作、动态绑定、泛型发现或 serializer 路径可用。
- 不声明 warning-free trimming、完整国际化数据、动态加载、任意 CLR façade 或所有 RID 的兼容性。

运行时／测试实现的证据入口仍是当前 [程序源码](../../../Jint.HostContinuations.AotSmoke/Program.cs) 和 [支持矩阵](SUPPORTED-SURFACE.md)，不是历史日志、二进制大小或某次警告统计。

## 业务集成要求

- 为每个 façade 建立实际 NativeAOT smoke，覆盖成功、错误、取消和线程所有权。
- 显式保留业务所需的类型／成员，逐项处理发布诊断；不要盲目关闭分析器。
- 如需移除 `TrimmerRootAssembly` 或收紧 warnings-as-errors，应在业务限定表面上逐步验证，而不是由本示例推断可裁剪性。
- 参数快照、结果转换和宿主事件循环配置均属于验证范围；托管测试通过不代表生成的 native binary 具有相同表现。
- 仍遵守 [线程与生命周期](THREADING-AND-LIFECYCLE.md) 和 [安全限制](SECURITY-AND-RISKS.md)，包括固定 owner 线程与终止模块图不可复用。
