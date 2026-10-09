# 动态 Scope 与对象 seal

## 用法

在显式 Scope 中初始化的函数，顶层属性按每次调用传入的 Scope 解析。不带 Scope 的入口创建的函数保持词法解析，之后传入 Scope 也不改变。

```csharp
using var engine = new Engine();
var parent = engine.Advanced.CreateScope();
engine.Execute(Engine.PrepareScript("""
    var count = 10;
    let captured = 7;
    function run() { count++; return runId + ':' + count + ':' + captured; }
    """), parent);
var entry = engine.GetValue("run", parent);
engine.Advanced.SealObject(parent.GlobalObject);
var a = engine.Advanced.CreateScope(parent.GlobalObject);
var b = engine.Advanced.CreateScope(parent.GlobalObject);
engine.SetValue("runId", "A", a);
engine.SetValue("runId", "B", b);
Console.WriteLine(engine.Call(a, entry).AsString()); // A:11:7
Console.WriteLine(engine.Call(b, entry).AsString()); // B:11:7
Console.WriteLine(engine.GetValue("count", parent).AsNumber()); // 10
```

指定 this 时用 `Call(callable, scope, thisObject, arguments)`；需要挂起时用带 `scope` 参数的 `InvokeWithHostContinuationsAsync`。

每个 Scope 的 CLR 状态放在 `JsScope.HostState`，request、result 和 final converter 在 owner 线程通过 `engine.Advanced.CurrentInvocationScope` 取得当前 Scope。`Engine.Global` 与 `Advanced.HostDefined` 不随 Scope 切换。

## Scope 规则

- 读取先查 child 自身属性，再沿固定的 Parent 查找；继承的 getter 以 child 为 receiver。
- 赋值、自增和顶层 `var`／函数声明写入当前 child，不改 Parent，也不调用 Parent 的 setter。
- `delete` 只删除 child 自身属性，删除后重新露出 Parent 的值。
- 参数、局部变量、闭包捕获和顶层 `let`／`const`／`class` 保持词法语义，多个 Scope 共享同一个捕获 binding。
- 嵌套对象按引用共享，`child.config.x = v` 对所有 Scope 可见。

## 对象 seal

`SealObject` 是不可撤销的浅保护，与 ECMAScript `Object.seal` 不同：对已 seal 对象自身的写入、删除、描述符与原型修改都会抛错，非严格模式也一样；不产生变化的操作仍合法。未 seal 的 child 可以遮蔽已 seal parent 的属性。闭包捕获和未 seal 的嵌套对象不受保护。

## 限制

- 同一 Engine、同一 owner 线程；传入其他 Engine 的值会被拒绝。
- 带 Scope 的执行不支持 Proxy、Promise、async／generator、模块、动态代码、`with` 和资源管理声明，遇到时明确拒绝。
- 支持同步执行不等于支持在该处挂起：getter、参数默认值、constructor 和 native callback 内不能等待宿主操作，会在操作启动前被拒绝。
- 正则、BigInt、Symbol、Map／Set、弱集合、Date／Intl／Temporal、类型化数组、同步 Atomics、同步迭代器 helpers、类和标签模板可以同步使用；这些对象的内部状态按同 Engine 的常规语义共享，不按 Scope 复制，也不支持 `SealObject`。
- 类的继承表达式和计算键、字段初始化内不能挂起。

## 有挂起 run 时加载脚本

存在挂起 run 时，owner 线程可在空闲 turn 用带 Scope 的 `Execute`、`Evaluate`、`Call` 和 `GetValue` 同步初始化新的脚本函数，再 seal 其导出并启动新的 run。已挂起的函数和执行帧不受影响。

```csharp
var scope = engine.Advanced.CreateScope();
var wrapper = engine.Evaluate(Engine.PrepareScript(
    "(function(exports) { exports.answer = () => 42; return exports; })"), scope);
var exports = new JsObject(engine);
engine.Call(wrapper, scope, JsValue.Undefined, [exports]);
engine.Advanced.SealObject(exports);
```

初始化过程不能挂起，也不能从 JS 回调中重入；不带 Scope 的入口、模块操作和未清空的微任务队列仍会被拒绝。初始化失败不回滚已执行的写入，也不影响其他 run。同步执行期间收到其他 run 的取消或故障时，清理会延后到该次执行完全退出。
